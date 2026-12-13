#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using SkiaSharp;
using AsObject = AssetStudio.Object;
using AsRenderer = AssetStudio.Renderer;
using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

public sealed class ParticleAssetResolver
{
    public Func<SerializedFile, int, long, AsObject?>? ResolvePPtrObject { get; init; }
    public Func<AsObject, OrderedDictionary?>? ReadObjectFields { get; init; }
    public TypeTreeStore? ExternalTypeTreeStore { get; init; }
    public IReadOnlyList<SerializedFile>? LoadedFiles { get; init; }
}

public static class ParticleSystemPreviewBuilder
{
    public const int MaxCollectedEmitters = 64;
    private const int MaxMeshPreviewTriangles = 1500;
    private const string StrippedFallbackNotice =
        "TypeTree stripped for ParticleSystem \u2014 rendering material preview with default emitter. Load a .tpk TypeTree schema for full module curves.";

    private static readonly string[] PriorityTexturePropertyNames =
    {
        "_BaseMap",
        "_BaseColorMap",
        "_MainTex",
        "_ParticleTex",
        "_Diffuse",
        "_Albedo",
        "_EmissiveColorMap",
        "_NoiseTex",
        "_Tex",
        "_Texture"
    };

    private static readonly string[] PriorityTintPropertyNames =
    {
        "_TintColor",
        "_BaseColor",
        "_Color",
        "_EmissiveColor",
        "_ColorTint",
        "_HDRColor",
        "_MainColor"
    };

    private sealed class BinaryParticleSystemRendererReader : AsRenderer
    {
        public BinaryParticleSystemRendererReader(ObjectReader reader) : base(reader)
        {
        }
    }

    private sealed class BinaryParticleSystemHeaderReader : Component
    {
        public float LengthInSec { get; } = 5f;
        public bool HasLength { get; }

        public BinaryParticleSystemHeaderReader(ObjectReader reader) : base(reader)
        {
            if (reader.RemainingBytes >= 4)
            {
                float len = reader.ReadSingle();
                if (float.IsFinite(len) && len >= 0.05f && len <= 600f)
                {
                    LengthInSec = len;
                    HasLength = true;
                }
            }
        }
    }

    private sealed class RendererInfo
    {
        public bool Enabled { get; set; } = true;
        public ParticleRenderMode RenderMode { get; set; } = ParticleRenderMode.Billboard;
        public float LengthScale { get; set; } = 2f;
        public float VelocityScale { get; set; }
        public float MinParticleSize { get; set; }
        public float MaxParticleSize { get; set; } = 0.5f;
        public NumVec3 Pivot { get; set; } = NumVec3.Zero;
        public int SortingOrder { get; set; }
        public string MaterialName { get; set; } = string.Empty;
        public string ShaderName { get; set; } = string.Empty;
        public ParticleBlendMode DetectedBlendMode { get; set; } = ParticleBlendMode.AlphaBlend;
        public NumVec4 MaterialTint { get; set; } = NumVec4.One;
        public string? TextureKey { get; set; }
        public NumVec2 TextureScale { get; set; } = NumVec2.One;
        public NumVec2 TextureOffset { get; set; } = NumVec2.Zero;
        public ParticleMeshWireframe? MeshPreview { get; set; }
    }

    public static bool CanPreviewObject(AsObject? obj, ParticleAssetResolver? resolver = null)
    {
        if (obj == null)
        {
            return false;
        }

        if (obj.type == ClassIDType.ParticleSystem || obj.type == ClassIDType.ParticleSystemRenderer)
        {
            return true;
        }

        if (obj is GameObject go)
        {
            return HasAnyParticleSystemInHierarchy(go, resolver, maxVisit: 128);
        }

        if (obj.type == ClassIDType.PrefabInstance)
        {
            var rootGo = TryResolvePrefabRootGameObject(obj, resolver);
            return rootGo != null && HasAnyParticleSystemInHierarchy(rootGo, resolver, maxVisit: 128);
        }

        return false;
    }

    public static ParticleEffectDocument? BuildFromObject(AsObject? rootObject, ParticleAssetResolver? resolver = null)
    {
        if (rootObject == null)
        {
            return null;
        }

        if (rootObject.type == ClassIDType.ParticleSystem)
        {
            var ownerGo = TryResolveOwnerGameObject(rootObject, resolver);
            if (ownerGo != null)
            {
                return BuildFromGameObjectHierarchy(ownerGo, rootObject.assetsFile?.fileName ?? string.Empty, resolver);
            }
            return BuildFromParticleSystem(rootObject, rendererObj: null, resolver);
        }

        if (rootObject.type == ClassIDType.ParticleSystemRenderer)
        {
            var ownerGo = TryResolveOwnerGameObject(rootObject, resolver);
            if (ownerGo != null)
            {
                return BuildFromGameObjectHierarchy(ownerGo, rootObject.assetsFile?.fileName ?? string.Empty, resolver);
            }
            return BuildOrphanRendererDocument(rootObject, resolver);
        }

        if (rootObject is GameObject go)
        {
            var doc = BuildFromGameObjectHierarchy(go, go.assetsFile?.fileName ?? string.Empty, resolver);
            return doc.Emitters.Count > 0 ? doc : null;
        }

        if (rootObject.type == ClassIDType.PrefabInstance)
        {
            var prefabRoot = TryResolvePrefabRootGameObject(rootObject, resolver);
            if (prefabRoot != null)
            {
                var doc = BuildFromGameObjectHierarchy(prefabRoot, rootObject.assetsFile?.fileName ?? string.Empty, resolver);
                return doc.Emitters.Count > 0 ? doc : null;
            }
        }

        return null;
    }

    public static ParticleEffectDocument BuildFromParticleSystem(
        AsObject particleSystemObj,
        AsObject? rendererObj = null,
        ParticleAssetResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(particleSystemObj);

        var textures = new Dictionary<string, SKBitmap>(StringComparer.Ordinal);
        var meshCache = new Dictionary<string, ParticleMeshWireframe?>(StringComparer.Ordinal);

        string name = $"ParticleSystem_{particleSystemObj.m_PathID}";
        long goPathId = 0;
        NumVec3 localPos = NumVec3.Zero;
        NumQuat localRot = NumQuat.Identity;
        NumVec3 localScale = NumVec3.One;
        NumMat4 worldMatrix = NumMat4.Identity;
        bool isActive = true;

        var ownerGo = TryResolveOwnerGameObject(particleSystemObj, resolver);
        if (ownerGo != null)
        {
            if (!string.IsNullOrWhiteSpace(ownerGo.m_Name))
            {
                name = ownerGo.m_Name;
            }
            goPathId = ownerGo.m_PathID;
            isActive = ownerGo.m_IsActive;

            if (rendererObj == null)
            {
                FindGameObjectParticleComponents(ownerGo, resolver, out _, out rendererObj, out var tr);
                if (tr != null)
                {
                    ExtractTransform(tr, out localPos, out localRot, out localScale);
                    worldMatrix = BuildLocalMatrix(NumVec3.Zero, localRot, localScale);
                }
            }
            else if (TryFindTransform(ownerGo, resolver, out var tr) && tr != null)
            {
                ExtractTransform(tr, out localPos, out localRot, out localScale);
                worldMatrix = BuildLocalMatrix(NumVec3.Zero, localRot, localScale);
            }
        }

        var spec = BuildEmitterSpec(
            name,
            goPathId,
            particleSystemObj,
            rendererObj,
            isActive,
            localPos,
            localRot,
            localScale,
            worldMatrix,
            textures,
            meshCache,
            resolver);

        var emitters = new List<ParticleEmitterSpec> { spec };
        return FinalizeDocument(
            title: name,
            sourceFileName: particleSystemObj.assetsFile?.fileName ?? string.Empty,
            emitters: emitters,
            textures: textures);
    }

    private static ParticleEffectDocument BuildOrphanRendererDocument(
        AsObject rendererObj,
        ParticleAssetResolver? resolver)
    {
        var textures = new Dictionary<string, SKBitmap>(StringComparer.Ordinal);
        var meshCache = new Dictionary<string, ParticleMeshWireframe?>(StringComparer.Ordinal);
        var rInfo = ExtractRendererInfo(rendererObj, textures, meshCache, resolver);
        string name = !string.IsNullOrWhiteSpace(rInfo.MaterialName)
            ? rInfo.MaterialName
            : $"ParticleSystemRenderer_{rendererObj.m_PathID}";

        var spec = BuildFallbackEmitterSpec(
            name: name,
            goPathId: 0,
            psPathId: rendererObj.m_PathID,
            isActiveInHierarchy: true,
            localPos: NumVec3.Zero,
            localRot: NumQuat.Identity,
            localScale: NumVec3.One,
            worldMatrix: NumMat4.Identity,
            duration: 5f,
            rendererInfo: rInfo);

        return FinalizeDocument(
            title: name,
            sourceFileName: rendererObj.assetsFile?.fileName ?? string.Empty,
            emitters: new[] { spec },
            textures: textures);
    }

    private static ParticleEffectDocument BuildFromGameObjectHierarchy(
        GameObject rootGo,
        string sourceFileName,
        ParticleAssetResolver? resolver)
    {
        var textures = new Dictionary<string, SKBitmap>(StringComparer.Ordinal);
        var meshCache = new Dictionary<string, ParticleMeshWireframe?>(StringComparer.Ordinal);
        var emitters = new List<ParticleEmitterSpec>();
        var visited = new HashSet<(SerializedFile?, long)>();

        var queue = new Queue<(GameObject Go, NumMat4 ParentWorld, bool ParentActive, bool IsRoot)>();
        queue.Enqueue((rootGo, NumMat4.Identity, true, true));

        while (queue.Count > 0 && emitters.Count < MaxCollectedEmitters)
        {
            var (go, parentWorld, parentActive, isRoot) = queue.Dequeue();
            if (!visited.Add((go.assetsFile, go.m_PathID)))
            {
                continue;
            }

            FindGameObjectParticleComponents(go, resolver, out var psObj, out var psrObj, out var transform);

            NumVec3 localPos = NumVec3.Zero;
            NumQuat localRot = NumQuat.Identity;
            NumVec3 localScale = NumVec3.One;
            if (transform != null)
            {
                ExtractTransform(transform, out localPos, out localRot, out localScale);
            }

            // Center root at origin so scene-placed VFX appear right on the preview grid,
            // while preserving root rotation/scale and all child relative offsets.
            NumMat4 worldMatrix = isRoot
                ? BuildLocalMatrix(NumVec3.Zero, localRot, localScale)
                : BuildLocalMatrix(localPos, localRot, localScale) * parentWorld;

            bool isActive = parentActive && go.m_IsActive;

            if (psObj != null)
            {
                string emitterName = !string.IsNullOrWhiteSpace(go.m_Name)
                    ? go.m_Name
                    : $"ParticleSystem_{psObj.m_PathID}";

                var spec = BuildEmitterSpec(
                    emitterName,
                    go.m_PathID,
                    psObj,
                    psrObj,
                    isActive,
                    localPos,
                    localRot,
                    localScale,
                    worldMatrix,
                    textures,
                    meshCache,
                    resolver);
                emitters.Add(spec);
            }
            else if (psrObj != null && isRoot)
            {
                var rInfo = ExtractRendererInfo(psrObj, textures, meshCache, resolver);
                string emitterName = !string.IsNullOrWhiteSpace(go.m_Name)
                    ? go.m_Name
                    : $"ParticleSystemRenderer_{psrObj.m_PathID}";
                emitters.Add(BuildFallbackEmitterSpec(
                    emitterName,
                    go.m_PathID,
                    psrObj.m_PathID,
                    isActive,
                    localPos,
                    localRot,
                    localScale,
                    worldMatrix,
                    duration: 5f,
                    rendererInfo: rInfo));
            }

            if (transform?.m_Children != null)
            {
                for (int i = 0; i < transform.m_Children.Length; i++)
                {
                    var childTrPtr = transform.m_Children[i];
                    if (childTrPtr == null || childTrPtr.IsNull)
                    {
                        continue;
                    }

                    var childTrObj = ResolvePPtr(go.assetsFile, childTrPtr.m_FileID, childTrPtr.m_PathID, resolver);
                    if (childTrObj is Transform childTr && childTr.m_GameObject is { IsNull: false } childGoPtr)
                    {
                        var childGoObj = ResolvePPtr(childTr.assetsFile, childGoPtr.m_FileID, childGoPtr.m_PathID, resolver);
                        if (childGoObj is GameObject childGo)
                        {
                            queue.Enqueue((childGo, worldMatrix, isActive, false));
                        }
                    }
                }
            }
        }

        string title = !string.IsNullOrWhiteSpace(rootGo.m_Name)
            ? rootGo.m_Name
            : emitters.Count > 0 ? emitters[0].Name : $"GameObject_{rootGo.m_PathID}";

        return FinalizeDocument(title, sourceFileName, emitters, textures);
    }

    private static ParticleEmitterSpec BuildEmitterSpec(
        string name,
        long goPathId,
        AsObject psObj,
        AsObject? rendererObj,
        bool isActiveInHierarchy,
        NumVec3 localPos,
        NumQuat localRot,
        NumVec3 localScale,
        NumMat4 worldMatrix,
        Dictionary<string, SKBitmap> textures,
        Dictionary<string, ParticleMeshWireframe?> meshCache,
        ParticleAssetResolver? resolver)
    {
        var rendererInfo = rendererObj != null
            ? ExtractRendererInfo(rendererObj, textures, meshCache, resolver)
            : new RendererInfo();

        var psFields = ReadFieldsWithFallback(psObj, resolver);
        if (psFields == null)
        {
            float fallbackDuration = 5f;
            if (TryReadBinaryParticleSystemHeader(psObj, out var header) && header != null && header.HasLength)
            {
                fallbackDuration = header.LengthInSec;
            }
            return BuildFallbackEmitterSpec(
                name,
                goPathId,
                psObj.m_PathID,
                isActiveInHierarchy,
                localPos,
                localRot,
                localScale,
                worldMatrix,
                fallbackDuration,
                rendererInfo);
        }

        return ParseEmitterFromDictionaries(
            name,
            goPathId,
            psObj.m_PathID,
            isActiveInHierarchy,
            localPos,
            localRot,
            localScale,
            worldMatrix,
            psFields,
            rendererInfo);
    }

    /// <summary>
    /// Parses a Unity <c>ParticleSystem</c> TypeTree <see cref="OrderedDictionary"/> (and optional
    /// <c>ParticleSystemRenderer</c> dictionary) into a strongly typed <see cref="ParticleEmitterSpec"/>.
    /// Exposed publicly for deterministic unit testing and external tooling.
    /// </summary>
    public static ParticleEmitterSpec ParseEmitterFromDictionaries(
        string name,
        OrderedDictionary particleSystemFields,
        OrderedDictionary? rendererFields = null,
        long gameObjectPathId = 0,
        long particleSystemPathId = 0,
        bool isActiveInHierarchy = true,
        NumMat4? worldMatrix = null)
    {
        ArgumentNullException.ThrowIfNull(particleSystemFields);
        var rInfo = new RendererInfo();
        if (rendererFields != null)
        {
            PopulateRendererInfoFromDict(rendererFields, rInfo);
        }

        return ParseEmitterFromDictionaries(
            name,
            gameObjectPathId,
            particleSystemPathId,
            isActiveInHierarchy,
            NumVec3.Zero,
            NumQuat.Identity,
            NumVec3.One,
            worldMatrix ?? NumMat4.Identity,
            particleSystemFields,
            rInfo);
    }

    private static ParticleEmitterSpec ParseEmitterFromDictionaries(
        string name,
        long goPathId,
        long psPathId,
        bool isActiveInHierarchy,
        NumVec3 localPos,
        NumQuat localRot,
        NumVec3 localScale,
        NumMat4 worldMatrix,
        OrderedDictionary psFields,
        RendererInfo rInfo)
    {
        // Main top-level fields
        float duration = ClampFinite(ReadFloat(psFields, "lengthInSec", 5f), 0.05f, 600f, 5f);
        float simSpeed = HasKey(psFields, "simulationSpeed")
            ? ClampFinite(ReadFloat(psFields, "simulationSpeed", 1f), 0.01f, 50f, 1f)
            : ClampFinite(ReadFloat(psFields, "speed", 1f), 0.01f, 50f, 1f);
        bool looping = ReadBool(psFields, "looping", true);
        bool prewarm = ReadBool(psFields, "prewarm", false);
        bool playOnAwake = ReadBool(psFields, "playOnAwake", true);
        bool autoRandomSeed = ReadBool(psFields, "autoRandomSeed", true);
        uint randomSeed = ReadUInt(psFields, "randomSeed", 0u);

        bool worldSimSpace = false;
        if (TryGetValue(psFields, "moveWithTransform", out var mwtObj) && mwtObj != null)
        {
            if (mwtObj is bool b)
            {
                // Older Unity: moveWithTransform == false -> World, true -> Local
                worldSimSpace = !b;
            }
            else
            {
                // Unity 5.5+: 0 = World, 1 = Local, 2 = Custom
                worldSimSpace = ConvertToInt(mwtObj, 1) == 0;
            }
        }

        ParticleMinMaxCurve startDelay = TryGetValue(psFields, "startDelay", out var sdObj) && sdObj != null
            ? ParseMinMaxCurveOrFloat(sdObj, 0f)
            : ParticleMinMaxCurve.FromConstant(0f);

        // InitialModule
        var initial = GetDict(psFields, "InitialModule");
        var startLifetime = ParseMinMaxCurveField(initial, "startLifetime", 5f);
        var startSpeed = ParseMinMaxCurveField(initial, "startSpeed", 5f);
        bool size3D = ReadBool(initial, "size3D", false);
        var startSizeX = ParseMinMaxCurveField(initial, "startSize", 1f);
        var startSizeY = HasKey(initial, "startSizeY") ? ParseMinMaxCurveField(initial, "startSizeY", 1f) : startSizeX;
        var startSizeZ = HasKey(initial, "startSizeZ") ? ParseMinMaxCurveField(initial, "startSizeZ", 1f) : startSizeX;
        bool rotation3D = ReadBool(initial, "rotation3D", false);
        var startRotZ = ParseMinMaxCurveField(initial, "startRotation", 0f);
        var startRotX = ParseMinMaxCurveField(initial, "startRotationX", 0f);
        var startRotY = ParseMinMaxCurveField(initial, "startRotationY", 0f);
        var startColor = ParseMinMaxGradientField(initial, "startColor", NumVec4.One);
        var gravityModifier = initial != null && TryGetValue(initial, "gravityModifier", out var gravObj) && gravObj != null
            ? ParseMinMaxCurveOrFloat(gravObj, 0f)
            : ParticleMinMaxCurve.FromConstant(0f);
        int maxParticles = Math.Clamp(ReadInt(initial, "maxNumParticles", 1000), 1, 10000);

        // EmissionModule
        var emission = GetDict(psFields, "EmissionModule");
        bool emissionEnabled = ReadBool(emission, "enabled", true);
        var rateOverTime = HasKey(emission, "rateOverTime")
            ? ParseMinMaxCurveField(emission, "rateOverTime", 10f)
            : HasKey(emission, "rate")
                ? ParseMinMaxCurveField(emission, "rate", 10f)
                : ParticleMinMaxCurve.FromConstant(10f);
        var rateOverDistance = ParseMinMaxCurveField(emission, "rateOverDistance", 0f);
        var bursts = ParseBursts(emission);

        // ShapeModule
        var shape = GetDict(psFields, "ShapeModule");
        bool shapeEnabled = ReadBool(shape, "enabled", true);
        int shapeTypeRaw = ReadInt(shape, "type", (int)ParticleShapeType.Cone);
        var shapeType = Enum.IsDefined(typeof(ParticleShapeType), shapeTypeRaw)
            ? (ParticleShapeType)shapeTypeRaw
            : ParticleShapeType.Cone;
        float radius = ReadMultiModeFloat(shape, "radius", 1f);
        float radiusThickness = Math.Clamp(ReadFloat(shape, "radiusThickness", 1f), 0f, 1f);
        float angleDegrees = ClampFinite(ReadFloat(shape, "angle", 25f), 0f, 90f, 25f);
        float length = ClampFinite(ReadFloat(shape, "length", 5f), 0f, 500f, 5f);
        float arcDegrees = ClampFinite(ReadMultiModeFloat(shape, "arc", 360f), 0f, 360f, 360f);
        float donutRadius = ClampFinite(ReadFloat(shape, "donutRadius", 0.2f), 0f, 100f, 0.2f);
        var shapePosition = ReadVector3(shape, "m_Position", NumVec3.Zero);
        var shapeRotation = ReadVector3(shape, "m_Rotation", NumVec3.Zero);
        NumVec3 shapeScale;
        if (HasKey(shape, "m_Scale"))
        {
            shapeScale = ReadVector3(shape, "m_Scale", NumVec3.One);
        }
        else if (HasKey(shape, "boxX") || HasKey(shape, "boxY") || HasKey(shape, "boxZ"))
        {
            shapeScale = new NumVec3(
                ReadFloat(shape, "boxX", 1f),
                ReadFloat(shape, "boxY", 1f),
                ReadFloat(shape, "boxZ", 1f));
        }
        else
        {
            shapeScale = NumVec3.One;
        }
        var boxThickness = ReadVector3(shape, "boxThickness", NumVec3.Zero);
        float randomDirectionAmount = Math.Clamp(ReadFloat(shape, "randomDirectionAmount", 0f), 0f, 1f);
        float sphericalDirectionAmount = Math.Clamp(ReadFloat(shape, "sphericalDirectionAmount", 0f), 0f, 1f);
        float randomPositionAmount = Math.Max(0f, ReadFloat(shape, "randomPositionAmount", 0f));

        // VelocityModule
        var velDict = GetDict(psFields, "VelocityModule");
        var velocityModule = new ParticleVelocityModule
        {
            Enabled = ReadBool(velDict, "enabled", false),
            InWorldSpace = ReadBool(velDict, "inWorldSpace", false),
            X = ParseMinMaxCurveField(velDict, "x", 0f),
            Y = ParseMinMaxCurveField(velDict, "y", 0f),
            Z = ParseMinMaxCurveField(velDict, "z", 0f),
            OrbitalX = ParseMinMaxCurveField(velDict, "orbitalX", 0f),
            OrbitalY = ParseMinMaxCurveField(velDict, "orbitalY", 0f),
            OrbitalZ = ParseMinMaxCurveField(velDict, "orbitalZ", 0f),
            Radial = ParseMinMaxCurveField(velDict, "radial", 0f),
            SpeedModifier = HasKey(velDict, "speedModifier")
                ? ParseMinMaxCurveField(velDict, "speedModifier", 1f)
                : ParticleMinMaxCurve.FromConstant(1f)
        };

        // ClampVelocityModule
        var clampDict = GetDict(psFields, "ClampVelocityModule");
        var clampVelocityModule = new ParticleClampVelocityModule
        {
            Enabled = ReadBool(clampDict, "enabled", false),
            Drag = ParseMinMaxCurveField(clampDict, "drag", 0f),
            Dampen = Math.Clamp(ReadFloat(clampDict, "dampen", 0f), 0f, 1f),
            Magnitude = ParseMinMaxCurveField(clampDict, "magnitude", 1f)
        };

        // ForceModule
        var forceDict = GetDict(psFields, "ForceModule");
        var forceModule = new ParticleForceModule
        {
            Enabled = ReadBool(forceDict, "enabled", false),
            InWorldSpace = ReadBool(forceDict, "inWorldSpace", false),
            X = ParseMinMaxCurveField(forceDict, "x", 0f),
            Y = ParseMinMaxCurveField(forceDict, "y", 0f),
            Z = ParseMinMaxCurveField(forceDict, "z", 0f)
        };

        // ColorModule
        var colorDict = GetDict(psFields, "ColorModule");
        var colorModule = new ParticleColorModule
        {
            Enabled = ReadBool(colorDict, "enabled", false),
            Gradient = ParseMinMaxGradientField(colorDict, "gradient", NumVec4.One)
        };

        // SizeModule
        var sizeDict = GetDict(psFields, "SizeModule");
        var sizeX = ParseMinMaxCurveField(sizeDict, "curve", 1f);
        var sizeModule = new ParticleSizeModule
        {
            Enabled = ReadBool(sizeDict, "enabled", false),
            SeparateAxes = ReadBool(sizeDict, "separateAxes", false),
            X = sizeX,
            Y = HasKey(sizeDict, "y") ? ParseMinMaxCurveField(sizeDict, "y", 1f) : sizeX,
            Z = HasKey(sizeDict, "z") ? ParseMinMaxCurveField(sizeDict, "z", 1f) : sizeX
        };

        // RotationModule
        var rotDict = GetDict(psFields, "RotationModule");
        var rotModule = new ParticleRotationModule
        {
            Enabled = ReadBool(rotDict, "enabled", false),
            SeparateAxes = ReadBool(rotDict, "separateAxes", false),
            Z = ParseMinMaxCurveField(rotDict, "curve", 0f),
            X = ParseMinMaxCurveField(rotDict, "x", 0f),
            Y = ParseMinMaxCurveField(rotDict, "y", 0f)
        };

        // NoiseModule
        var noiseDict = GetDict(psFields, "NoiseModule");
        float scrollSpeed = 0f;
        if (noiseDict != null && TryGetValue(noiseDict, "scrollSpeed", out var scrollObj) && scrollObj != null)
        {
            scrollSpeed = ParseMinMaxCurveOrFloat(scrollObj, 0f).Evaluate(0f, 0.5f);
        }
        var noiseModule = new ParticleNoiseModule
        {
            Enabled = ReadBool(noiseDict, "enabled", false),
            Frequency = ClampFinite(ReadFloat(noiseDict, "frequency", 0.5f), 0.01f, 50f, 0.5f),
            Strength = ParseMinMaxCurveField(noiseDict, "strength", 1f),
            ScrollSpeed = ClampFinite(scrollSpeed, -50f, 50f, 0f)
        };

        // UVModule
        var uvDict = GetDict(psFields, "UVModule");
        var uvModule = new ParticleUvModule
        {
            Enabled = ReadBool(uvDict, "enabled", false),
            TilesX = Math.Clamp(ReadInt(uvDict, "tilesX", 1), 1, 64),
            TilesY = Math.Clamp(ReadInt(uvDict, "tilesY", 1), 1, 64),
            AnimationType = ReadInt(uvDict, "animationType", 0),
            RowIndex = Math.Max(0, ReadInt(uvDict, "rowIndex", 0)),
            Cycles = ClampFinite(ReadFloat(uvDict, "cycles", 1f), 0f, 100f, 1f),
            FrameOverTime = ParseMinMaxCurveField(uvDict, "frameOverTime", 0f),
            StartFrame = ParseMinMaxCurveField(uvDict, "startFrame", 0f)
        };

        string summary = ParticleEmitterSpec.BuildModuleSummary(
            shapeEnabled,
            shapeType,
            emissionEnabled,
            rateOverTime,
            bursts,
            colorModule,
            sizeModule,
            rotModule,
            velocityModule,
            forceModule,
            noiseModule,
            uvModule,
            rInfo.RenderMode,
            rInfo.DetectedBlendMode,
            usedStrippedFallback: false);

        return new ParticleEmitterSpec
        {
            Name = name,
            GameObjectPathId = goPathId,
            ParticleSystemPathId = psPathId,
            IsActiveInHierarchy = isActiveInHierarchy,
            IsRendererEnabled = rInfo.Enabled,
            UsedStrippedFallback = false,
            LocalPosition = localPos,
            LocalRotation = localRot,
            LocalScale = localScale,
            WorldMatrix = worldMatrix,

            Duration = duration,
            SimulationSpeed = simSpeed,
            Looping = looping,
            Prewarm = prewarm,
            PlayOnAwake = playOnAwake,
            StartDelay = startDelay,
            StartLifetime = startLifetime,
            StartSpeed = startSpeed,
            Size3D = size3D,
            StartSizeX = startSizeX,
            StartSizeY = startSizeY,
            StartSizeZ = startSizeZ,
            Rotation3D = rotation3D,
            StartRotationX = startRotX,
            StartRotationY = startRotY,
            StartRotationZ = startRotZ,
            StartColor = startColor,
            GravityModifier = gravityModifier,
            WorldSimulationSpace = worldSimSpace,
            MaxParticles = maxParticles,
            RandomSeed = randomSeed,
            AutoRandomSeed = autoRandomSeed,

            EmissionEnabled = emissionEnabled,
            RateOverTime = rateOverTime,
            RateOverDistance = rateOverDistance,
            Bursts = bursts,

            ShapeEnabled = shapeEnabled,
            ShapeType = shapeType,
            Radius = radius,
            RadiusThickness = radiusThickness,
            AngleDegrees = angleDegrees,
            Length = length,
            ArcDegrees = arcDegrees,
            DonutRadius = donutRadius,
            ShapePosition = shapePosition,
            ShapeRotationDegrees = shapeRotation,
            ShapeScale = shapeScale,
            BoxThickness = boxThickness,
            RandomDirectionAmount = randomDirectionAmount,
            SphericalDirectionAmount = sphericalDirectionAmount,
            RandomPositionAmount = randomPositionAmount,

            Velocity = velocityModule,
            ClampVelocity = clampVelocityModule,
            Force = forceModule,
            ColorOverLifetime = colorModule,
            SizeOverLifetime = sizeModule,
            RotationOverLifetime = rotModule,
            Noise = noiseModule,
            TextureSheetAnimation = uvModule,

            RenderMode = rInfo.RenderMode,
            LengthScale = rInfo.LengthScale,
            VelocityScale = rInfo.VelocityScale,
            MinParticleSize = rInfo.MinParticleSize,
            MaxParticleSize = rInfo.MaxParticleSize,
            Pivot = rInfo.Pivot,
            SortingOrder = rInfo.SortingOrder,
            MaterialName = rInfo.MaterialName,
            ShaderName = rInfo.ShaderName,
            DetectedBlendMode = rInfo.DetectedBlendMode,
            MaterialTint = rInfo.MaterialTint,
            TextureKey = rInfo.TextureKey,
            TextureScale = rInfo.TextureScale,
            TextureOffset = rInfo.TextureOffset,
            MeshPreview = rInfo.MeshPreview,

            ModuleSummary = summary
        };
    }

    private static ParticleEmitterSpec BuildFallbackEmitterSpec(
        string name,
        long goPathId,
        long psPathId,
        bool isActiveInHierarchy,
        NumVec3 localPos,
        NumQuat localRot,
        NumVec3 localScale,
        NumMat4 worldMatrix,
        float duration,
        RendererInfo rendererInfo)
    {
        var rate = ParticleMinMaxCurve.FromConstant(18f);
        var colorMod = new ParticleColorModule
        {
            Enabled = true,
            Gradient = ParticleMinMaxGradient.FromGradient(new ParticleGradient
            {
                ColorKeys = new[]
                {
                    new ParticleColorKey(0f, 1f, 1f, 1f, 1f),
                    new ParticleColorKey(1f, 1f, 1f, 1f, 1f)
                },
                AlphaKeys = new[]
                {
                    new ParticleAlphaKey(0f, 0f),
                    new ParticleAlphaKey(0.15f, 1f),
                    new ParticleAlphaKey(0.8f, 0.85f),
                    new ParticleAlphaKey(1f, 0f)
                }
            })
        };
        var sizeMod = new ParticleSizeModule
        {
            Enabled = true,
            X = ParticleMinMaxCurve.FromCurve(1f, new[]
            {
                new ParticleKeyframe(0f, 0.4f, 0f, 1.5f),
                new ParticleKeyframe(0.5f, 1.0f, 0f, 0f),
                new ParticleKeyframe(1f, 0.7f, -0.6f, 0f)
            })
        };
        var emptyVel = new ParticleVelocityModule();
        var emptyForce = new ParticleForceModule();
        var emptyRot = new ParticleRotationModule();
        var emptyNoise = new ParticleNoiseModule();
        var emptyUv = new ParticleUvModule();

        // Point fallback cone upward (+Y) unless transform already rotated
        NumVec3 fallbackShapeRot = localRot == NumQuat.Identity
            ? new NumVec3(-90f, 0f, 0f)
            : NumVec3.Zero;

        string summary = ParticleEmitterSpec.BuildModuleSummary(
            shapeEnabled: true,
            ParticleShapeType.Cone,
            emissionEnabled: true,
            rate,
            Array.Empty<ParticleBurst>(),
            colorMod,
            sizeMod,
            emptyRot,
            emptyVel,
            emptyForce,
            emptyNoise,
            emptyUv,
            rendererInfo.RenderMode,
            rendererInfo.DetectedBlendMode,
            usedStrippedFallback: true);

        return new ParticleEmitterSpec
        {
            Name = name,
            GameObjectPathId = goPathId,
            ParticleSystemPathId = psPathId,
            IsActiveInHierarchy = isActiveInHierarchy,
            IsRendererEnabled = rendererInfo.Enabled,
            UsedStrippedFallback = true,
            LocalPosition = localPos,
            LocalRotation = localRot,
            LocalScale = localScale,
            WorldMatrix = worldMatrix,

            Duration = ClampFinite(duration, 1f, 30f, 5f),
            SimulationSpeed = 1f,
            Looping = true,
            Prewarm = true,
            PlayOnAwake = true,
            StartLifetime = ParticleMinMaxCurve.FromTwoConstants(1.4f, 2.4f),
            StartSpeed = ParticleMinMaxCurve.FromTwoConstants(1.2f, 2.4f),
            StartSizeX = ParticleMinMaxCurve.FromTwoConstants(0.35f, 0.65f),
            StartSizeY = ParticleMinMaxCurve.FromTwoConstants(0.35f, 0.65f),
            StartSizeZ = ParticleMinMaxCurve.FromTwoConstants(0.35f, 0.65f),
            StartRotationZ = ParticleMinMaxCurve.FromTwoConstants(-MathF.PI, MathF.PI),
            StartColor = ParticleMinMaxGradient.FromColor(NumVec4.One),
            MaxParticles = 256,

            EmissionEnabled = true,
            RateOverTime = rate,
            ShapeEnabled = true,
            ShapeType = ParticleShapeType.Cone,
            Radius = 0.45f,
            AngleDegrees = 22f,
            Length = 2f,
            ShapeRotationDegrees = fallbackShapeRot,

            ColorOverLifetime = colorMod,
            SizeOverLifetime = sizeMod,

            RenderMode = rendererInfo.RenderMode,
            LengthScale = rendererInfo.LengthScale,
            VelocityScale = rendererInfo.VelocityScale,
            MinParticleSize = rendererInfo.MinParticleSize,
            MaxParticleSize = rendererInfo.MaxParticleSize,
            Pivot = rendererInfo.Pivot,
            SortingOrder = rendererInfo.SortingOrder,
            MaterialName = rendererInfo.MaterialName,
            ShaderName = rendererInfo.ShaderName,
            DetectedBlendMode = rendererInfo.DetectedBlendMode,
            MaterialTint = rendererInfo.MaterialTint,
            TextureKey = rendererInfo.TextureKey,
            TextureScale = rendererInfo.TextureScale,
            TextureOffset = rendererInfo.TextureOffset,
            MeshPreview = rendererInfo.MeshPreview,
            ModuleSummary = summary
        };
    }

    private static RendererInfo ExtractRendererInfo(
        AsObject rendererObj,
        Dictionary<string, SKBitmap> textures,
        Dictionary<string, ParticleMeshWireframe?> meshCache,
        ParticleAssetResolver? resolver)
    {
        var info = new RendererInfo();
        var fields = ReadFieldsWithFallback(rendererObj, resolver);

        Material? material = null;
        Mesh? mesh = null;

        if (fields != null)
        {
            PopulateRendererInfoFromDict(fields, info);

            // Resolve first valid Material from m_Materials
            if (TryGetValue(fields, "m_Materials", out var matsObj) && matsObj is IList matsList)
            {
                for (int i = 0; i < matsList.Count; i++)
                {
                    if (TryReadPPtr(matsList[i], out int fid, out long pid))
                    {
                        var resolved = ResolvePPtr(rendererObj.assetsFile, fid, pid, resolver);
                        if (resolved is Material mat)
                        {
                            material = mat;
                            break;
                        }
                    }
                }
            }

            // Resolve Mesh when Mesh render mode is active (or available)
            if (info.RenderMode == ParticleRenderMode.Mesh)
            {
                foreach (var meshKey in new[] { "m_Mesh", "m_Mesh1", "m_Mesh2", "m_Mesh3" })
                {
                    if (TryGetValue(fields, meshKey, out var meshPtrObj) && TryReadPPtr(meshPtrObj, out int fid, out long pid))
                    {
                        var resolved = ResolvePPtr(rendererObj.assetsFile, fid, pid, resolver);
                        if (resolved is Mesh m)
                        {
                            mesh = m;
                            break;
                        }
                    }
                }
            }
        }
        else if (TryReadBinaryRenderer(rendererObj, out var binRenderer) && binRenderer != null)
        {
            info.Enabled = binRenderer.m_Enabled;
            info.SortingOrder = binRenderer.m_SortingOrder;
            if (binRenderer.m_Materials != null)
            {
                for (int i = 0; i < binRenderer.m_Materials.Length; i++)
                {
                    var matPtr = binRenderer.m_Materials[i];
                    if (matPtr != null && !matPtr.IsNull)
                    {
                        var resolved = ResolvePPtr(rendererObj.assetsFile, matPtr.m_FileID, matPtr.m_PathID, resolver);
                        if (resolved is Material mat)
                        {
                            material = mat;
                            break;
                        }
                    }
                }
            }
        }

        if (material != null)
        {
            ExtractMaterialInfo(material, info, textures, resolver);
        }

        if (mesh != null)
        {
            string meshCacheKey = $"{mesh.assetsFile?.fileName ?? string.Empty}:{mesh.m_PathID}";
            if (!meshCache.TryGetValue(meshCacheKey, out var wireframe))
            {
                wireframe = ExtractMeshWireframe(mesh);
                meshCache[meshCacheKey] = wireframe;
            }
            info.MeshPreview = wireframe;
        }

        return info;
    }

    private static void PopulateRendererInfoFromDict(OrderedDictionary fields, RendererInfo info)
    {
        info.Enabled = ReadBool(fields, "m_Enabled", true);
        info.SortingOrder = ReadInt(fields, "m_SortingOrder", 0);

        int renderModeRaw = ReadInt(fields, "m_RenderMode", (int)ParticleRenderMode.Billboard);
        info.RenderMode = Enum.IsDefined(typeof(ParticleRenderMode), renderModeRaw)
            ? (ParticleRenderMode)renderModeRaw
            : ParticleRenderMode.Billboard;

        info.LengthScale = ClampFinite(ReadFloat(fields, "m_LengthScale", 2f), -50f, 50f, 2f);
        info.VelocityScale = ClampFinite(ReadFloat(fields, "m_VelocityScale", 0f), -50f, 50f, 0f);
        info.MinParticleSize = ClampFinite(ReadFloat(fields, "m_MinParticleSize", 0f), 0f, 10f, 0f);
        info.MaxParticleSize = ClampFinite(ReadFloat(fields, "m_MaxParticleSize", 0.5f), 0.01f, 10f, 0.5f);
        info.Pivot = ReadVector3(fields, "m_Pivot", NumVec3.Zero);
    }

    private static void ExtractMaterialInfo(
        Material material,
        RendererInfo info,
        Dictionary<string, SKBitmap> textures,
        ParticleAssetResolver? resolver)
    {
        info.MaterialName = material.m_Name ?? string.Empty;

        Shader? shader = null;
        if (material.m_Shader != null && !material.m_Shader.IsNull)
        {
            var resolvedShader = ResolvePPtr(material.assetsFile, material.m_Shader.m_FileID, material.m_Shader.m_PathID, resolver);
            if (resolvedShader is Shader s)
            {
                shader = s;
                info.ShaderName = s.DisplayName ?? s.m_Name ?? string.Empty;
            }
        }

        info.DetectedBlendMode = DetectBlendMode(material, info.ShaderName, shader);

        var props = material.m_SavedProperties;
        if (props == null)
        {
            return;
        }

        // Extract main texture & UV scale/offset
        UnityTexEnv? chosenTexEnv = null;
        Texture2D? chosenTex2D = null;

        if (props.m_TexEnvs is { Length: > 0 } texEnvs)
        {
            for (int p = 0; p < PriorityTexturePropertyNames.Length && chosenTex2D == null; p++)
            {
                string key = PriorityTexturePropertyNames[p];
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (string.Equals(texEnvs[i].Key, key, StringComparison.OrdinalIgnoreCase)
                        && texEnvs[i].Value?.m_Texture is { IsNull: false } texPtr)
                    {
                        var resolved = ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver);
                        if (resolved is Texture2D t2d)
                        {
                            chosenTexEnv = texEnvs[i].Value;
                            chosenTex2D = t2d;
                            break;
                        }
                    }
                }
            }

            if (chosenTex2D == null)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    var env = texEnvs[i].Value;
                    if (env?.m_Texture is { IsNull: false } texPtr)
                    {
                        var resolved = ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver);
                        if (resolved is Texture2D t2d)
                        {
                            chosenTexEnv = env;
                            chosenTex2D = t2d;
                            break;
                        }
                    }
                }
            }
        }

        if (chosenTexEnv != null)
        {
            float sx = float.IsFinite(chosenTexEnv.m_Scale.X) && MathF.Abs(chosenTexEnv.m_Scale.X) > 1e-5f ? chosenTexEnv.m_Scale.X : 1f;
            float sy = float.IsFinite(chosenTexEnv.m_Scale.Y) && MathF.Abs(chosenTexEnv.m_Scale.Y) > 1e-5f ? chosenTexEnv.m_Scale.Y : 1f;
            float ox = float.IsFinite(chosenTexEnv.m_Offset.X) ? chosenTexEnv.m_Offset.X : 0f;
            float oy = float.IsFinite(chosenTexEnv.m_Offset.Y) ? chosenTexEnv.m_Offset.Y : 0f;
            info.TextureScale = new NumVec2(sx, sy);
            info.TextureOffset = new NumVec2(ox, oy);
        }

        if (chosenTex2D != null)
        {
            string texKey = $"{chosenTex2D.assetsFile?.fileName ?? string.Empty}:{chosenTex2D.m_PathID}";
            if (!textures.ContainsKey(texKey))
            {
                try
                {
                    var bmp = chosenTex2D.ConvertToImage(flip: true);
                    if (bmp != null)
                    {
                        textures[texKey] = bmp;
                    }
                }
                catch
                {
                    // Skip unreadable texture and allow renderer soft-glow fallback
                }
            }
            if (textures.ContainsKey(texKey))
            {
                info.TextureKey = texKey;
            }
        }

        // Extract tint color
        if (props.m_Colors is { Length: > 0 } colors)
        {
            for (int p = 0; p < PriorityTintPropertyNames.Length; p++)
            {
                string key = PriorityTintPropertyNames[p];
                bool matched = false;
                for (int i = 0; i < colors.Length; i++)
                {
                    if (string.Equals(colors[i].Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        var c = colors[i].Value;
                        // Unity legacy particle shaders multiply _TintColor by 2.0
                        float boost = string.Equals(key, "_TintColor", StringComparison.OrdinalIgnoreCase) ? 2f : 1f;
                        float r = ClampFinite(c.R * boost, 0f, 4f, 1f);
                        float g = ClampFinite(c.G * boost, 0f, 4f, 1f);
                        float b = ClampFinite(c.B * boost, 0f, 4f, 1f);
                        float a = ClampFinite(c.A * boost, 0f, 1f, 1f);
                        // Avoid completely invisible white/zero alpha fallback tints on emissive-only colors
                        if (string.Equals(key, "_EmissiveColor", StringComparison.OrdinalIgnoreCase) && a <= 0.001f)
                        {
                            a = 1f;
                        }
                        info.MaterialTint = new NumVec4(r, g, b, a);
                        matched = true;
                        break;
                    }
                }
                if (matched)
                {
                    break;
                }
            }
        }
    }

    public static ParticleBlendMode DetectBlendMode(Material? material, string shaderName, Shader? shader = null)
    {
        if (material != null)
        {
            // 1. Check explicit GPU blend factor floats / ints (_DstBlend, _SrcBlend, _Blend, _BlendMode)
            bool hasSrc = TryGetMaterialScalar(material, "_SrcBlend", out float srcBlend)
                || TryGetMaterialScalar(material, "_SrcBlendFactor", out srcBlend);
            bool hasDst = TryGetMaterialScalar(material, "_DstBlend", out float dstBlend)
                || TryGetMaterialScalar(material, "_DstBlendFactor", out dstBlend);

            if (hasDst)
            {
                int dst = (int)MathF.Round(dstBlend);
                int src = hasSrc ? (int)MathF.Round(srcBlend) : 5; // default SrcAlpha
                if (dst == 1) // BlendMode.One
                {
                    return ParticleBlendMode.Additive;
                }
                if (dst == 2 || src == 2) // BlendMode.DstColor
                {
                    return ParticleBlendMode.Multiply;
                }
                if (dst == 10) // BlendMode.OneMinusSrcAlpha
                {
                    return src == 1 ? ParticleBlendMode.PremultipliedAlpha : ParticleBlendMode.AlphaBlend;
                }
            }

            if (TryGetMaterialScalar(material, "_Blend", out float urpBlend))
            {
                int b = (int)MathF.Round(urpBlend);
                switch (b)
                {
                    case 1: return ParticleBlendMode.PremultipliedAlpha;
                    case 2: return ParticleBlendMode.Additive;
                    case 3: return ParticleBlendMode.Multiply;
                    case 0: return ParticleBlendMode.AlphaBlend;
                }
            }

            if (TryGetMaterialScalar(material, "_BlendMode", out float blendModeVal))
            {
                int bm = (int)MathF.Round(blendModeVal);
                // HDRP / custom shader conventions: 0=Alpha, 1=Additive, 2=Additive/Multiply, 4=Premul
                if (bm == 1) return ParticleBlendMode.Additive;
                if (bm == 4) return ParticleBlendMode.PremultipliedAlpha;
            }

            // 2. Check shader keywords
            if (material.m_ValidKeywords is { Length: > 0 } keywords)
            {
                for (int i = 0; i < keywords.Length; i++)
                {
                    string kw = keywords[i];
                    if (string.IsNullOrEmpty(kw)) continue;
                    if (kw.Contains("_BLENDMODE_ADD", StringComparison.OrdinalIgnoreCase)
                        || kw.Contains("ADDITIVE", StringComparison.OrdinalIgnoreCase)
                        || kw.Equals("_ADD", StringComparison.OrdinalIgnoreCase))
                    {
                        return ParticleBlendMode.Additive;
                    }
                    if (kw.Contains("_BLENDMODE_MULTIPLY", StringComparison.OrdinalIgnoreCase)
                        || kw.Equals("MULTIPLY", StringComparison.OrdinalIgnoreCase))
                    {
                        return ParticleBlendMode.Multiply;
                    }
                    if (kw.Contains("_ALPHAPREMULTIPLY_ON", StringComparison.OrdinalIgnoreCase)
                        || kw.Contains("PREMULTIPLY", StringComparison.OrdinalIgnoreCase))
                    {
                        return ParticleBlendMode.PremultipliedAlpha;
                    }
                }
            }
        }

        // 3. Check parsed shader subshader pass blend state if fixed (not property-driven)
        if (shader?.m_ParsedForm?.m_SubShaders is { Length: > 0 } subShaders)
        {
            var firstPass = subShaders[0]?.m_Passes?.FirstOrDefault();
            var rt0 = firstPass?.m_State?.rtBlend is { Length: > 0 } rts ? rts[0] : null;
            if (rt0 != null && string.IsNullOrEmpty(rt0.destBlend?.name))
            {
                int dst = (int)MathF.Round(rt0.destBlend?.val ?? 0f);
                int src = (int)MathF.Round(rt0.srcBlend?.val ?? 1f);
                if (dst == 1) return ParticleBlendMode.Additive;
                if (dst == 2 || src == 2) return ParticleBlendMode.Multiply;
                if (dst == 10) return src == 1 ? ParticleBlendMode.PremultipliedAlpha : ParticleBlendMode.AlphaBlend;
            }
        }

        // 4. Heuristic from shader name & material name
        string combined = $"{shaderName} {material?.m_Name ?? string.Empty}";
        if (ContainsAnyToken(combined, "Additive", "SoftAdditive", "LinearDodge", "Glow", "Beam", "Spark", "Fire", "Flame", "Lightning", "Flare", "Laser", "Energy")
            || ContainsStandaloneWord(combined, "Add"))
        {
            return ParticleBlendMode.Additive;
        }
        if (ContainsAnyToken(combined, "Multiply") || ContainsStandaloneWord(combined, "Mul"))
        {
            return ParticleBlendMode.Multiply;
        }
        if (ContainsAnyToken(combined, "Premultiply", "Premul"))
        {
            return ParticleBlendMode.PremultipliedAlpha;
        }

        return ParticleBlendMode.AlphaBlend;
    }

    private static bool TryGetMaterialScalar(Material material, string propertyName, out float value)
    {
        value = 0f;
        var props = material.m_SavedProperties;
        if (props == null)
        {
            return false;
        }

        if (props.m_Floats != null)
        {
            for (int i = 0; i < props.m_Floats.Length; i++)
            {
                if (string.Equals(props.m_Floats[i].Key, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = props.m_Floats[i].Value;
                    return true;
                }
            }
        }

        if (props.m_Ints != null)
        {
            for (int i = 0; i < props.m_Ints.Length; i++)
            {
                if (string.Equals(props.m_Ints[i].Key, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = props.m_Ints[i].Value;
                    return true;
                }
            }
        }

        return false;
    }

    private static ParticleMeshWireframe? ExtractMeshWireframe(Mesh mesh)
    {
        try
        {
            mesh.EnsureProcessed();
            var rawVerts = mesh.m_Vertices;
            var rawIndices = mesh.m_Indices;
            if (rawVerts == null || rawVerts.Length < 9 || rawIndices == null || rawIndices.Count < 3)
            {
                return null;
            }

            int vertCount = rawVerts.Length / 3;
            var vertices = new NumVec3[vertCount];
            float maxRadiusSq = 0f;
            for (int i = 0; i < vertCount; i++)
            {
                var v = new NumVec3(rawVerts[i * 3], rawVerts[i * 3 + 1], rawVerts[i * 3 + 2]);
                vertices[i] = v;
                float rSq = v.LengthSquared();
                if (rSq > maxRadiusSq)
                {
                    maxRadiusSq = rSq;
                }
            }

            NumVec2[] uvs;
            if (mesh.m_UV0 is { Length: >= 2 } rawUv && rawUv.Length >= vertCount * 2)
            {
                uvs = new NumVec2[vertCount];
                for (int i = 0; i < vertCount; i++)
                {
                    uvs[i] = new NumVec2(rawUv[i * 2], rawUv[i * 2 + 1]);
                }
            }
            else
            {
                uvs = new NumVec2[vertCount];
            }

            int totalTris = rawIndices.Count / 3;
            int stride = Math.Max(1, (totalTris + MaxMeshPreviewTriangles - 1) / MaxMeshPreviewTriangles);
            int outTriCount = (totalTris + stride - 1) / stride;
            var tris = new List<int>(outTriCount * 3);
            for (int t = 0; t < totalTris; t += stride)
            {
                int i0 = (int)rawIndices[t * 3];
                int i1 = (int)rawIndices[t * 3 + 1];
                int i2 = (int)rawIndices[t * 3 + 2];
                if ((uint)i0 < (uint)vertCount && (uint)i1 < (uint)vertCount && (uint)i2 < (uint)vertCount)
                {
                    tris.Add(i0);
                    tris.Add(i1);
                    tris.Add(i2);
                }
            }

            if (tris.Count < 3)
            {
                return null;
            }

            return new ParticleMeshWireframe
            {
                Vertices = vertices,
                TriangleIndices = tris.ToArray(),
                UVs = uvs,
                BoundsRadius = MathF.Max(0.1f, MathF.Sqrt(maxRadiusSq))
            };
        }
        catch
        {
            return null;
        }
    }

    private static ParticleEffectDocument FinalizeDocument(
        string title,
        string sourceFileName,
        IReadOnlyList<ParticleEmitterSpec> emitters,
        Dictionary<string, SKBitmap> textures)
    {
        bool hasStripped = false;
        float maxDuration = 0f;

        NumVec3 minB = new(float.PositiveInfinity);
        NumVec3 maxB = new(float.NegativeInfinity);

        for (int i = 0; i < emitters.Count; i++)
        {
            var e = emitters[i];
            if (e.UsedStrippedFallback)
            {
                hasStripped = true;
            }
            if (e.Duration > maxDuration)
            {
                maxDuration = e.Duration;
            }

            NumVec3 origin = NumVec3.Transform(NumVec3.Zero, e.WorldMatrix);
            float shapeExtent = EstimateEmitterExtent(e);
            var ext = new NumVec3(shapeExtent);
            minB = NumVec3.Min(minB, origin - ext);
            maxB = NumVec3.Max(maxB, origin + ext);
        }

        NumVec3 boundsCenter = NumVec3.Zero;
        float boundsRadius = 3f;
        if (emitters.Count > 0 && float.IsFinite(minB.X) && float.IsFinite(maxB.X))
        {
            boundsCenter = (minB + maxB) * 0.5f;
            boundsRadius = Math.Clamp((maxB - minB).Length() * 0.5f, 1.25f, 40f);
        }

        float suggestedDuration = maxDuration > 0.05f
            ? Math.Clamp(maxDuration, 1f, 30f)
            : 5f;

        return new ParticleEffectDocument
        {
            Title = string.IsNullOrWhiteSpace(title) ? "ParticleSystem" : title,
            SourceFileName = sourceFileName,
            DiagnosticNotice = hasStripped ? StrippedFallbackNotice : string.Empty,
            HasStrippedFallback = hasStripped,
            Emitters = emitters,
            Textures = textures,
            SuggestedDuration = suggestedDuration,
            BoundsCenter = boundsCenter,
            BoundsRadius = boundsRadius
        };
    }

    private static float EstimateEmitterExtent(ParticleEmitterSpec e)
    {
        float life = Math.Clamp(e.StartLifetime.EstimateMaxValue(), 0.2f, 5f);
        float speed = Math.Clamp(MathF.Abs(e.StartSpeed.EstimateMaxValue()), 0f, 12f);
        float size = Math.Clamp(MathF.Abs(e.StartSizeX.EstimateMaxValue()), 0.1f, 6f);
        float shapeSize = MathF.Max(e.Radius, MathF.Max(e.ShapeScale.X, MathF.Max(e.ShapeScale.Y, e.ShapeScale.Z)));
        shapeSize = Math.Clamp(shapeSize, 0.25f, 15f);
        float travel = MathF.Min(speed * life * 0.45f, 10f);
        return Math.Clamp(shapeSize + travel + size, 1.0f, 18f);
    }

    // ---------- Hierarchy & PPtr Helpers ----------

    private static bool HasAnyParticleSystemInHierarchy(GameObject rootGo, ParticleAssetResolver? resolver, int maxVisit)
    {
        var visited = new HashSet<(SerializedFile?, long)>();
        var queue = new Queue<GameObject>();
        queue.Enqueue(rootGo);
        int visits = 0;

        while (queue.Count > 0 && visits < maxVisit)
        {
            var go = queue.Dequeue();
            if (!visited.Add((go.assetsFile, go.m_PathID)))
            {
                continue;
            }
            visits++;

            FindGameObjectParticleComponents(go, resolver, out var psObj, out var psrObj, out var transform);
            if (psObj != null || psrObj != null)
            {
                return true;
            }

            if (transform?.m_Children != null)
            {
                for (int i = 0; i < transform.m_Children.Length; i++)
                {
                    var childPtr = transform.m_Children[i];
                    if (childPtr == null || childPtr.IsNull) continue;
                    var childTrObj = ResolvePPtr(go.assetsFile, childPtr.m_FileID, childPtr.m_PathID, resolver);
                    if (childTrObj is Transform childTr && childTr.m_GameObject is { IsNull: false } childGoPtr)
                    {
                        var childGoObj = ResolvePPtr(childTr.assetsFile, childGoPtr.m_FileID, childGoPtr.m_PathID, resolver);
                        if (childGoObj is GameObject childGo)
                        {
                            queue.Enqueue(childGo);
                        }
                    }
                }
            }
        }

        return false;
    }

    private static GameObject? TryResolvePrefabRootGameObject(AsObject prefabObj, ParticleAssetResolver? resolver)
    {
        var fields = ReadFieldsWithFallback(prefabObj, resolver);
        if (fields == null)
        {
            return null;
        }

        if (TryGetValue(fields, "m_RootGameObject", out var rootPtrObj) && TryReadPPtr(rootPtrObj, out int fid, out long pid))
        {
            if (ResolvePPtr(prefabObj.assetsFile, fid, pid, resolver) is GameObject go)
            {
                return go;
            }
        }

        return null;
    }

    private static GameObject? TryResolveOwnerGameObject(AsObject componentObj, ParticleAssetResolver? resolver)
    {
        if (componentObj is Component comp && comp.m_GameObject is { IsNull: false } compGoPtr)
        {
            if (ResolvePPtr(componentObj.assetsFile, compGoPtr.m_FileID, compGoPtr.m_PathID, resolver) is GameObject go)
            {
                return go;
            }
        }

        var fields = ReadFieldsWithFallback(componentObj, resolver);
        if (fields != null && TryGetValue(fields, "m_GameObject", out var goPtrObj) && TryReadPPtr(goPtrObj, out int fid, out long pid))
        {
            if (ResolvePPtr(componentObj.assetsFile, fid, pid, resolver) is GameObject go)
            {
                return go;
            }
        }

        if (componentObj.type == ClassIDType.ParticleSystemRenderer && TryReadBinaryRenderer(componentObj, out var binRenderer) && binRenderer?.m_GameObject is { IsNull: false } binPtr)
        {
            if (ResolvePPtr(componentObj.assetsFile, binPtr.m_FileID, binPtr.m_PathID, resolver) is GameObject go)
            {
                return go;
            }
        }

        if (componentObj.type == ClassIDType.ParticleSystem && TryReadBinaryParticleSystemHeader(componentObj, out var header) && header?.m_GameObject is { IsNull: false } hPtr)
        {
            if (ResolvePPtr(componentObj.assetsFile, hPtr.m_FileID, hPtr.m_PathID, resolver) is GameObject go)
            {
                return go;
            }
        }

        return null;
    }

    private static void FindGameObjectParticleComponents(
        GameObject go,
        ParticleAssetResolver? resolver,
        out AsObject? particleSystemObj,
        out AsObject? rendererObj,
        out Transform? transform)
    {
        particleSystemObj = null;
        rendererObj = null;
        transform = go.m_Transform;

        if (go.m_Components == null)
        {
            return;
        }

        for (int i = 0; i < go.m_Components.Length; i++)
        {
            var ptr = go.m_Components[i];
            if (ptr == null || ptr.IsNull)
            {
                continue;
            }

            // IMPORTANT: ParticleSystem and ParticleSystemRenderer instantiate as plain AssetStudio.Object
            // (not Component), so always resolve as AssetStudio.Object!
            var compObj = ResolvePPtr(go.assetsFile, ptr.m_FileID, ptr.m_PathID, resolver);
            if (compObj == null)
            {
                continue;
            }

            if (compObj.type == ClassIDType.ParticleSystem && particleSystemObj == null)
            {
                particleSystemObj = compObj;
            }
            else if (compObj.type == ClassIDType.ParticleSystemRenderer && rendererObj == null)
            {
                rendererObj = compObj;
            }
            else if (transform == null && compObj is Transform tr)
            {
                transform = tr;
            }
        }
    }

    private static bool TryFindTransform(GameObject go, ParticleAssetResolver? resolver, out Transform? transform)
    {
        FindGameObjectParticleComponents(go, resolver, out _, out _, out transform);
        return transform != null;
    }

    private static void ExtractTransform(Transform transform, out NumVec3 pos, out NumQuat rot, out NumVec3 scale)
    {
        pos = new NumVec3(transform.m_LocalPosition.X, transform.m_LocalPosition.Y, transform.m_LocalPosition.Z);
        var q = new NumQuat(transform.m_LocalRotation.X, transform.m_LocalRotation.Y, transform.m_LocalRotation.Z, transform.m_LocalRotation.W);
        rot = q.LengthSquared() > 1e-8f ? NumQuat.Normalize(q) : NumQuat.Identity;
        scale = new NumVec3(
            float.IsFinite(transform.m_LocalScale.X) ? transform.m_LocalScale.X : 1f,
            float.IsFinite(transform.m_LocalScale.Y) ? transform.m_LocalScale.Y : 1f,
            float.IsFinite(transform.m_LocalScale.Z) ? transform.m_LocalScale.Z : 1f);
    }

    private static NumMat4 BuildLocalMatrix(NumVec3 position, NumQuat rotation, NumVec3 scale)
    {
        return NumMat4.CreateScale(scale)
            * NumMat4.CreateFromQuaternion(rotation)
            * NumMat4.CreateTranslation(position);
    }

    private static AsObject? ResolvePPtr(SerializedFile? ownerFile, int fileId, long pathId, ParticleAssetResolver? resolver)
    {
        if (ownerFile == null || pathId == 0 || fileId < 0)
        {
            return null;
        }

        if (resolver?.ResolvePPtrObject != null)
        {
            try
            {
                var resolved = resolver.ResolvePPtrObject(ownerFile, fileId, pathId);
                if (resolved != null)
                {
                    return resolved;
                }
            }
            catch
            {
                // Fall through to PPtr.TryGet
            }
        }

        var pptr = new PPtr<AsObject>(fileId, pathId, ownerFile);
        return pptr.TryGet(out var obj) ? obj : null;
    }

    // ---------- TypeTree Resolution & Binary Fallback Readers ----------

    private static OrderedDictionary? ReadFieldsWithFallback(AsObject obj, ParticleAssetResolver? resolver)
    {
        if (resolver?.ReadObjectFields != null)
        {
            try
            {
                var provided = resolver.ReadObjectFields(obj);
                if (provided != null)
                {
                    return provided;
                }
            }
            catch
            {
                // Fall through to built-in readers
            }
        }

        // 1. Direct embedded TypeTree
        try
        {
            var direct = obj.ToType();
            if (direct != null)
            {
                return direct;
            }
        }
        catch
        {
            // Continue to external/borrowed TypeTree resolution
        }

        var sf = obj.assetsFile;
        if (sf?.reader == null)
        {
            return null;
        }

        // 2. External TypeTreeStore (.tpk / .json / ExtractTypeTree archive)
        var store = resolver?.ExternalTypeTreeStore ?? sf.assetsManager?.TypeTreeStore;
        if (store != null && store.HasAnySchemas)
        {
            var st = obj.serializedType;
            if (store.TryGetForType((int)obj.type, obj.version, st?.m_TypeTreeHash ?? st?.m_OldTypeHash, st?.m_ScriptID, out var externalTree)
                && externalTree != null)
            {
                if (TryReadWithTypeTree(obj, externalTree, requireExactBytes: false, out var extDict))
                {
                    return extDict;
                }
            }
        }

        // 3. Borrow matching TypeTree from another loaded SerializedFile (same ClassID + Unity major/minor version)
        IReadOnlyList<SerializedFile>? loadedFiles = resolver?.LoadedFiles ?? sf.assetsManager?.assetsFileList;
        if (loadedFiles != null && loadedFiles.Count > 0)
        {
            var candidates = FindCompatibleBorrowedTypeTrees(obj, loadedFiles);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (TryReadWithTypeTree(obj, candidates[i], requireExactBytes: true, out var borrowedDict))
                {
                    return borrowedDict;
                }
            }
        }

        return null;
    }

    private static List<TypeTree> FindCompatibleBorrowedTypeTrees(AsObject targetObj, IReadOnlyList<SerializedFile> loadedFiles)
    {
        var scored = new List<(int Score, TypeTree Tree)>();
        var targetSf = targetObj.assetsFile;
        var targetVer = targetObj.version ?? targetSf?.version;
        int targetClassId = (int)targetObj.type;
        byte[]? targetHash = targetObj.serializedType?.m_TypeTreeHash ?? targetObj.serializedType?.m_OldTypeHash;

        SerializedFile[] snapshot;
        try
        {
            snapshot = loadedFiles.ToArray();
        }
        catch
        {
            return new List<TypeTree>();
        }

        for (int f = 0; f < snapshot.Length; f++)
        {
            var sf = snapshot[f];
            if (sf == null || ReferenceEquals(sf, targetSf) || sf.m_Types == null)
            {
                continue;
            }

            bool majorMinorMatch = targetVer is { Length: >= 2 }
                && sf.version is { Length: >= 2 }
                && targetVer[0] == sf.version[0]
                && targetVer[1] == sf.version[1];

            for (int t = 0; t < sf.m_Types.Count; t++)
            {
                var st = sf.m_Types[t];
                if (st.classID != targetClassId || st.m_Type?.m_Nodes is not { Count: > 0 })
                {
                    continue;
                }

                bool hashMatch = HashesEqual(targetHash, st.m_TypeTreeHash) || HashesEqual(targetHash, st.m_OldTypeHash);
                if (!hashMatch && !majorMinorMatch)
                {
                    continue;
                }

                int score = 0;
                if (hashMatch) score += 1000;
                if (majorMinorMatch) score += 100;
                if (targetVer is { Length: >= 3 } && sf.version is { Length: >= 3 } && targetVer[2] == sf.version[2])
                {
                    score += 20;
                }
                scored.Add((score, st.m_Type));
            }
        }

        scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        var result = new List<TypeTree>(scored.Count);
        for (int i = 0; i < scored.Count; i++)
        {
            result.Add(scored[i].Tree);
        }
        return result;
    }

    private static bool TryReadWithTypeTree(AsObject obj, TypeTree tree, bool requireExactBytes, out OrderedDictionary? dict)
    {
        dict = null;
        FileReader? cloned = null;
        try
        {
            var freshReader = CreateFreshObjectReader(obj, out cloned);
            if (freshReader == null)
            {
                return false;
            }

            if (!TypeTreeHelper.TryReadType(tree, freshReader, out var parsed, out _) || parsed == null)
            {
                return false;
            }

            long consumed = freshReader.Position - freshReader.byteStart;
            if (requireExactBytes && consumed != freshReader.byteSize)
            {
                return false;
            }

            dict = parsed;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            cloned?.Dispose();
        }
    }

    private static bool TryReadBinaryRenderer(AsObject rendererObj, out BinaryParticleSystemRendererReader? parsed)
    {
        parsed = null;
        FileReader? cloned = null;
        try
        {
            var freshReader = CreateFreshObjectReader(rendererObj, out cloned);
            if (freshReader == null)
            {
                return false;
            }
            parsed = new BinaryParticleSystemRendererReader(freshReader);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            cloned?.Dispose();
        }
    }

    private static bool TryReadBinaryParticleSystemHeader(AsObject psObj, out BinaryParticleSystemHeaderReader? parsed)
    {
        parsed = null;
        FileReader? cloned = null;
        try
        {
            var freshReader = CreateFreshObjectReader(psObj, out cloned);
            if (freshReader == null)
            {
                return false;
            }
            parsed = new BinaryParticleSystemHeaderReader(freshReader);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            cloned?.Dispose();
        }
    }

    private static ObjectReader? CreateFreshObjectReader(AsObject obj, out FileReader? clonedFileReader)
    {
        clonedFileReader = null;
        var sf = obj.assetsFile;
        if (sf?.reader == null)
        {
            return null;
        }

        ObjectInfo? info = null;
        sf.ObjectInfoDic?.TryGetValue(obj.m_PathID, out info);
        info ??= new ObjectInfo
        {
            byteStart = obj.reader?.byteStart ?? 0,
            byteSize = obj.byteSize,
            classID = (int)obj.type,
            m_PathID = obj.m_PathID,
            serializedType = obj.serializedType
        };

        clonedFileReader = sf.reader.Clone();
        return new ObjectReader(clonedFileReader, sf, info);
    }

    // ---------- TypeTree Dictionary Parsing Helpers ----------

    private static IReadOnlyList<ParticleBurst> ParseBursts(OrderedDictionary? emission)
    {
        if (emission == null)
        {
            return Array.Empty<ParticleBurst>();
        }

        var result = new List<ParticleBurst>();

        if (TryGetValue(emission, "m_Bursts", out var burstsObj) && burstsObj is IList list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not IDictionary bDict)
                {
                    continue;
                }

                float time = Math.Max(0f, ReadFloat(bDict, "time", 0f));
                ParticleMinMaxCurve countCurve;
                if (HasKey(bDict, "countCurve"))
                {
                    countCurve = ParseMinMaxCurveField(bDict, "countCurve", 30f);
                }
                else
                {
                    float minC = ReadFloat(bDict, "minCount", ReadFloat(bDict, "cnt", 30f));
                    float maxC = ReadFloat(bDict, "maxCount", minC);
                    countCurve = MathF.Abs(maxC - minC) > 1e-4f
                        ? ParticleMinMaxCurve.FromTwoConstants(minC, maxC)
                        : ParticleMinMaxCurve.FromConstant(maxC);
                }

                int cycleCount = ReadInt(bDict, "cycleCount", 1);
                float repeatInterval = ClampFinite(ReadFloat(bDict, "repeatInterval", 0.01f), 0.01f, 600f, 0.01f);
                float probability = Math.Clamp(ReadFloat(bDict, "probability", 1f), 0f, 1f);
                result.Add(new ParticleBurst(time, countCurve, cycleCount, repeatInterval, probability));
            }
        }
        else if (HasKey(emission, "m_BurstCount"))
        {
            int count = Math.Clamp(ReadInt(emission, "m_BurstCount", 0), 0, 4);
            for (int i = 0; i < count; i++)
            {
                float time = Math.Max(0f, ReadFloat(emission, $"time{i}", 0f));
                float cnt = Math.Max(0f, ReadFloat(emission, $"cnt{i}", 0f));
                if (cnt > 0f)
                {
                    result.Add(new ParticleBurst(time, ParticleMinMaxCurve.FromConstant(cnt), 1, 0.01f, 1f));
                }
            }
        }

        return result;
    }

    private static ParticleMinMaxCurve ParseMinMaxCurveField(IDictionary? parent, string key, float defaultValue)
    {
        if (parent == null || !TryGetValue(parent, key, out var obj) || obj == null)
        {
            return ParticleMinMaxCurve.FromConstant(defaultValue);
        }
        return ParseMinMaxCurveOrFloat(obj, defaultValue);
    }

    private static ParticleMinMaxCurve ParseMinMaxCurveOrFloat(object obj, float defaultValue)
    {
        if (obj is IDictionary dict)
        {
            int mode = ReadInt(dict, "minMaxState", ParticleMinMaxCurve.ModeConstant);
            float scalar = ClampFinite(ReadFloat(dict, "scalar", defaultValue), -100000f, 100000f, defaultValue);
            float minScalar = HasKey(dict, "minScalar")
                ? ClampFinite(ReadFloat(dict, "minScalar", scalar), -100000f, 100000f, scalar)
                : scalar;
            var maxCurve = ParseAnimationCurve(GetDict(dict, "maxCurve"));
            var minCurve = ParseAnimationCurve(GetDict(dict, "minCurve"));

            return new ParticleMinMaxCurve
            {
                Mode = mode,
                Scalar = scalar,
                MinScalar = minScalar,
                MaxCurve = maxCurve,
                MinCurve = minCurve
            };
        }

        float val = ConvertToFloat(obj, defaultValue);
        return ParticleMinMaxCurve.FromConstant(ClampFinite(val, -100000f, 100000f, defaultValue));
    }

    private static ParticleKeyframe[]? ParseAnimationCurve(IDictionary? curveDict)
    {
        if (curveDict == null || !TryGetValue(curveDict, "m_Curve", out var listObj) || listObj is not IList list || list.Count == 0)
        {
            return null;
        }

        var keys = new List<ParticleKeyframe>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is not IDictionary kDict)
            {
                continue;
            }
            float time = ReadFloat(kDict, "time", 0f);
            float value = ReadFloat(kDict, "value", 0f);
            float inSlope = ReadFloat(kDict, "inSlope", 0f);
            float outSlope = ReadFloat(kDict, "outSlope", 0f);
            if (float.IsFinite(time) && float.IsFinite(value))
            {
                keys.Add(new ParticleKeyframe(time, value, inSlope, outSlope));
            }
        }

        if (keys.Count == 0)
        {
            return null;
        }

        keys.Sort(static (a, b) => a.Time.CompareTo(b.Time));
        return keys.ToArray();
    }

    private static ParticleMinMaxGradient ParseMinMaxGradientField(IDictionary? parent, string key, NumVec4 defaultColor)
    {
        if (parent == null || !TryGetValue(parent, key, out var obj) || obj is not IDictionary dict)
        {
            return ParticleMinMaxGradient.FromColor(defaultColor);
        }

        int mode = ReadInt(dict, "minMaxState", ParticleMinMaxGradient.ModeColor);
        var minColor = ParseColorValue(GetRaw(dict, "minColor"), defaultColor);
        var maxColor = ParseColorValue(GetRaw(dict, "maxColor"), defaultColor);
        var minGrad = ParseGradient(GetDict(dict, "minGradient"));
        var maxGrad = ParseGradient(GetDict(dict, "maxGradient"));

        return new ParticleMinMaxGradient
        {
            Mode = mode,
            MinColor = minColor,
            MaxColor = maxColor,
            MinGradient = minGrad,
            MaxGradient = maxGrad
        };
    }

    private static ParticleGradient? ParseGradient(IDictionary? gradDict)
    {
        if (gradDict == null)
        {
            return null;
        }

        int numColorKeys = Math.Clamp(ReadInt(gradDict, "m_NumColorKeys", 0), 0, 8);
        int numAlphaKeys = Math.Clamp(ReadInt(gradDict, "m_NumAlphaKeys", 0), 0, 8);
        bool fixedMode = ReadInt(gradDict, "m_Mode", 0) == 1;

        var rawKeys = new NumVec4[8];
        for (int i = 0; i < 8; i++)
        {
            rawKeys[i] = ParseColorValue(GetRaw(gradDict, $"key{i}"), NumVec4.One);
        }

        var colorKeys = new ParticleColorKey[numColorKeys];
        for (int i = 0; i < numColorKeys; i++)
        {
            float cTime = Math.Clamp(ReadFloat(gradDict, $"ctime{i}", 0f) / 65535f, 0f, 1f);
            var k = rawKeys[i];
            colorKeys[i] = new ParticleColorKey(cTime, k.X, k.Y, k.Z, 1f);
        }
        Array.Sort(colorKeys, static (a, b) => a.Time.CompareTo(b.Time));

        var alphaKeys = new ParticleAlphaKey[numAlphaKeys];
        for (int i = 0; i < numAlphaKeys; i++)
        {
            float aTime = Math.Clamp(ReadFloat(gradDict, $"atime{i}", 0f) / 65535f, 0f, 1f);
            float alpha = Math.Clamp(rawKeys[i].W, 0f, 1f);
            alphaKeys[i] = new ParticleAlphaKey(aTime, alpha);
        }
        Array.Sort(alphaKeys, static (a, b) => a.Time.CompareTo(b.Time));

        return new ParticleGradient
        {
            ColorKeys = colorKeys,
            AlphaKeys = alphaKeys,
            FixedMode = fixedMode
        };
    }

    private static NumVec4 ParseColorValue(object? obj, NumVec4 fallback)
    {
        if (obj == null)
        {
            return fallback;
        }

        if (obj is IDictionary dict)
        {
            if (HasKey(dict, "rgba") && !HasKey(dict, "r"))
            {
                uint packed = ReadUInt(dict, "rgba", 0xFFFFFFFFu);
                return UnpackRgba32(packed);
            }
            float r = ClampFinite(ReadFloat(dict, "r", fallback.X), 0f, 8f, fallback.X);
            float g = ClampFinite(ReadFloat(dict, "g", fallback.Y), 0f, 8f, fallback.Y);
            float b = ClampFinite(ReadFloat(dict, "b", fallback.Z), 0f, 8f, fallback.Z);
            float a = ClampFinite(ReadFloat(dict, "a", fallback.W), 0f, 1f, fallback.W);
            return new NumVec4(r, g, b, a);
        }

        if (obj is uint u32)
        {
            return UnpackRgba32(u32);
        }
        if (obj is int i32)
        {
            return UnpackRgba32(unchecked((uint)i32));
        }

        return fallback;
    }

    private static NumVec4 UnpackRgba32(uint rgba)
    {
        return new NumVec4(
            (rgba & 0xFFu) / 255f,
            ((rgba >> 8) & 0xFFu) / 255f,
            ((rgba >> 16) & 0xFFu) / 255f,
            ((rgba >> 24) & 0xFFu) / 255f);
    }

    private static float ReadMultiModeFloat(IDictionary? dict, string key, float defaultValue)
    {
        if (dict == null || !TryGetValue(dict, key, out var obj) || obj == null)
        {
            return defaultValue;
        }
        if (obj is IDictionary sub)
        {
            return ClampFinite(ReadFloat(sub, "value", defaultValue), -10000f, 10000f, defaultValue);
        }
        return ClampFinite(ConvertToFloat(obj, defaultValue), -10000f, 10000f, defaultValue);
    }

    private static NumVec3 ReadVector3(IDictionary? parent, string key, NumVec3 fallback)
    {
        if (parent == null || !TryGetValue(parent, key, out var obj) || obj is not IDictionary dict)
        {
            return fallback;
        }
        return new NumVec3(
            ClampFinite(ReadFloat(dict, "x", fallback.X), -10000f, 10000f, fallback.X),
            ClampFinite(ReadFloat(dict, "y", fallback.Y), -10000f, 10000f, fallback.Y),
            ClampFinite(ReadFloat(dict, "z", fallback.Z), -10000f, 10000f, fallback.Z));
    }

    private static bool TryReadPPtr(object? obj, out int fileId, out long pathId)
    {
        fileId = 0;
        pathId = 0;
        if (obj is not IDictionary dict)
        {
            return false;
        }
        if (!TryGetValue(dict, "m_PathID", out var pidObj) || pidObj == null)
        {
            return false;
        }
        fileId = ReadInt(dict, "m_FileID", 0);
        pathId = ConvertToLong(pidObj, 0L);
        return pathId != 0 && fileId >= 0;
    }

    private static OrderedDictionary? GetDict(IDictionary? dict, string key)
    {
        if (dict != null && TryGetValue(dict, key, out var val))
        {
            if (val is OrderedDictionary od)
            {
                return od;
            }
            if (val is IDictionary genericDict)
            {
                var copy = new OrderedDictionary();
                foreach (DictionaryEntry entry in genericDict)
                {
                    copy[entry.Key] = entry.Value;
                }
                return copy;
            }
        }
        return null;
    }

    private static object? GetRaw(IDictionary? dict, string key)
    {
        return dict != null && TryGetValue(dict, key, out var val) ? val : null;
    }

    private static bool HasKey(IDictionary? dict, string key)
    {
        return dict != null && dict.Contains(key);
    }

    private static bool TryGetValue(IDictionary dict, string key, out object? value)
    {
        if (dict.Contains(key))
        {
            value = dict[key];
            return true;
        }
        value = null;
        return false;
    }

    private static float ReadFloat(IDictionary? dict, string key, float defaultValue)
    {
        if (dict == null || !TryGetValue(dict, key, out var val) || val == null)
        {
            return defaultValue;
        }
        return ConvertToFloat(val, defaultValue);
    }

    private static int ReadInt(IDictionary? dict, string key, int defaultValue)
    {
        if (dict == null || !TryGetValue(dict, key, out var val) || val == null)
        {
            return defaultValue;
        }
        return ConvertToInt(val, defaultValue);
    }

    private static uint ReadUInt(IDictionary? dict, string key, uint defaultValue)
    {
        if (dict == null || !TryGetValue(dict, key, out var val) || val == null)
        {
            return defaultValue;
        }
        return val switch
        {
            uint u => u,
            int i => unchecked((uint)i),
            ulong ul => unchecked((uint)ul),
            long l => unchecked((uint)l),
            ushort us => us,
            short s => unchecked((uint)s),
            byte b => b,
            sbyte sb => unchecked((uint)sb),
            IConvertible conv => TryConvert(() => Convert.ToUInt32(conv, CultureInfo.InvariantCulture), defaultValue),
            _ => defaultValue
        };
    }

    private static bool ReadBool(IDictionary? dict, string key, bool defaultValue)
    {
        if (dict == null || !TryGetValue(dict, key, out var val) || val == null)
        {
            return defaultValue;
        }
        return val switch
        {
            bool b => b,
            byte by => by != 0,
            sbyte sb => sb != 0,
            int i => i != 0,
            uint u => u != 0,
            short s => s != 0,
            ushort us => us != 0,
            IConvertible conv => TryConvert(() => Convert.ToBoolean(conv, CultureInfo.InvariantCulture), defaultValue),
            _ => defaultValue
        };
    }

    private static float ConvertToFloat(object val, float defaultValue) => val switch
    {
        float f => f,
        double d => (float)d,
        int i => i,
        uint u => u,
        short s => s,
        ushort us => us,
        byte b => b,
        sbyte sb => sb,
        long l => l,
        ulong ul => ul,
        IConvertible conv => TryConvert(() => Convert.ToSingle(conv, CultureInfo.InvariantCulture), defaultValue),
        _ => defaultValue
    };

    private static int ConvertToInt(object val, int defaultValue) => val switch
    {
        int i => i,
        uint u => unchecked((int)u),
        short s => s,
        ushort us => us,
        byte b => b,
        sbyte sb => sb,
        bool bo => bo ? 1 : 0,
        long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
        float f => (int)MathF.Round(f),
        double d => (int)Math.Round(d),
        IConvertible conv => TryConvert(() => Convert.ToInt32(conv, CultureInfo.InvariantCulture), defaultValue),
        _ => defaultValue
    };

    private static long ConvertToLong(object val, long defaultValue) => val switch
    {
        long l => l,
        int i => i,
        ulong ul => unchecked((long)ul),
        uint u => u,
        short s => s,
        ushort us => us,
        IConvertible conv => TryConvert(() => Convert.ToInt64(conv, CultureInfo.InvariantCulture), defaultValue),
        _ => defaultValue
    };

    private static T TryConvert<T>(Func<T> fn, T fallback)
    {
        try
        {
            return fn();
        }
        catch
        {
            return fallback;
        }
    }

    private static float ClampFinite(float value, float min, float max, float fallback)
    {
        return float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
    }

    private static bool HashesEqual(byte[]? a, byte[]? b)
    {
        if (a == null || b == null || a.Length != 16 || b.Length != 16)
        {
            return false;
        }
        bool anyNonZero = false;
        for (int i = 0; i < 16; i++)
        {
            if (a[i] != b[i]) return false;
            if (a[i] != 0) anyNonZero = true;
        }
        return anyNonZero;
    }

    private static bool ContainsAnyToken(string text, params string[] tokens)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        for (int i = 0; i < tokens.Length; i++)
        {
            if (text.Contains(tokens[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsStandaloneWord(string text, string word)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        int idx = 0;
        while ((idx = text.IndexOf(word, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool startOk = idx == 0 || !char.IsLetter(text[idx - 1]);
            int end = idx + word.Length;
            bool endOk = end >= text.Length || !char.IsLetter(text[end]);
            if (startOk && endOk)
            {
                return true;
            }
            idx += word.Length;
        }
        return false;
    }
}

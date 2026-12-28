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
    private const string StrippedFallbackNotice =
        "TypeTree stripped for ParticleSystem \u2014 rendering material preview with default emitter. Load a .tpk TypeTree schema for full module curves.";

    private const int PrimaryColorTextureSlotCount = 46;

    private static readonly string[] PriorityTexturePropertyNames =
    {
        "_BaseMap",
        "_BaseColorMap",
        "_MainTex",
        "_UnlitColorMap",
        "_Main",
        "_Main_Tex",
        "_MainTexture",
        "_Texture2D",
        "_BaseTex",
        "_ColorTex",
        "_ParticleTex",
        "_SpriteTex",
        "_SpriteMap",
        "_Flipbook",
        "_FlipbookTex",
        "_Diffuse",
        "_DiffuseTex",
        "_DiffuseMap",
        "_Albedo",
        "_AlbedoTex",
        "_AlbedoMap",
        "_EmissiveColorMap",
        "_EmissiveTex",
        "_EmissiveMap",
        "_GlowTex",
        "_GlowMap",
        "_SparkTex",
        "_SparkMap",
        "_TrailTex",
        "_TrailMap",
        "_RibbonTex",
        "_RibbonMap",
        "_FireTex",
        "_FireTexture",
        "_FlameTex",
        "_FlameTexture",
        "_SmokeTex",
        "_SmokeTexture",
        "_FoamTex",
        "_FoamMap",
        "_FoamTexture",
        "_WaterTex",
        "_WaterMap",
        "_WaterTexture",
        "_CausticTex",
        "_CausticsTex",
        "_RippleTex",
        "_RippleMap",
        "_CloudTex",
        "_CloudMap",
        "_PatternTex",
        "_PatternMap",
        "_Main02",
        "_MainTex2",
        "_Tex",
        "_Texture",
        "_NoiseTex",
        "_NoiseTexture",
        "_Noise",
        "_TextureSample0",
        "_FlowTex",
        "_DetailTex"
    };

    private static readonly string[] AlphaMaskTexturePropertyNames =
    {
        "_Alpha",
        "_AlphaTex",
        "_AlphaMap",
        "_AlphaMask",
        "_MaskTex",
        "_MaskTexture",
        "_Mask",
        "_OpacityMap",
        "_OpacityTex",
        "_OpacityTexture",
        "_Transparency",
        "_TransparencyTex",
        "_SmokeMask",
        "_AlphaNoise",
        "_ShapeTex",
        "_ShapeMask",
        "_CutoutTex"
    };

    private static readonly string[] DissolveTexturePropertyNames =
    {
        "_DissolveTex",
        "_DissolveMap",
        "_DissolveTexture",
        "_Dissolve",
        "_MainTexture_Dissolve"
    };

    private static readonly string[] DistortionTexturePropertyNames =
    {
        "_OpacityTexture",
        "_DistortTexture",
        "_DistortTex",
        "_DistortionTex",
        "_Distortion",
        "_FlowMap",
        "_FlowTex",
        "_NoiseTex",
        "_NoiseTexture",
        "_Noise",
        "_BumpMap",
        "_NormalMap"
    };

    private static readonly string[] ExcludedFallbackTextureTokens =
    {
        "Distortion",
        "Distort",
        "Dissolve",
        "Bump",
        "Normal",
        "Vertex_Offset",
        "VertexOffset",
        "FlowMap",
        "Lightmap",
        "ShadowMask",
        "Metallic",
        "Roughness",
        "MaskMap",
        "Detail",
        "MipInfo",
        "Gradient",
        "LUT"
    };

    private static readonly string[] HardExcludedTextureTokens =
    {
        "Bump",
        "Normal",
        "Vertex_Offset",
        "VertexOffset",
        "Lightmap",
        "ShadowMask",
        "Metallic",
        "Roughness",
        "MaskMap",
        "MipInfo",
        "Gradient",
        "LUT"
    };

    private static readonly string[] PriorityTintPropertyNames =
    {
        "_TintColor",
        "_BaseColor",
        "_Main_Color",
        "_MainColor",
        "_MainTexColor",
        "_Color",
        "_FoamColor",
        "_WaterColor",
        "_ShallowColor",
        "_DeepColor",
        "_RippleColor",
        "_EmissiveColor",
        "_ColorTint",
        "_HDRColor"
    };

    private static readonly string[] SecondaryFallbackTintPropertyNames =
    {
        "_GlowColor",
        "_EmissionColor",
        "_EmisColor",
        "_EdgeColor",
        "_CoreColor",
        "_StartColor",
        "_TintColor1",
        "_FogColor",
        "_Tint",
        "_Color0",
        "_ColorA"
    };

    private static readonly string[] ExcludedColorVectorTokens =
    {
        "Tiling",
        "Offset",
        "Scroll",
        "Speed",
        "Params",
        "Remap",
        "MipInfo",
        "Constants",
        "Shadow",
        "Spec",
        "AddSubDiff",
        "Mask",
        "UV",
        "Panning",
        "Scale",
        "Step",
        "Dir",
        "Center"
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
                if (float.IsFinite(len) && len > 0f)
                {
                    LengthInSec = len;
                    HasLength = true;
                }
            }
        }
    }

    private sealed class MaterialExtractResult
    {
        public string MaterialName { get; set; } = string.Empty;
        public string ShaderName { get; set; } = string.Empty;
        public ParticleBlendMode DetectedBlendMode { get; set; } = ParticleBlendMode.AlphaBlend;
        public NumVec4 MaterialTint { get; set; } = NumVec4.One;
        public string? TextureKey { get; set; }
        public string? BumpTextureKey { get; set; }
        public NumVec2 TextureScale { get; set; } = NumVec2.One;
        public NumVec2 TextureOffset { get; set; } = NumVec2.Zero;
        public bool IsDistortionOnly { get; set; }
        public bool SoftParticlesEnabled { get; set; }
        public float SoftParticleInvFade { get; set; } = 1f;
        public bool DistortionEnabled { get; set; }
        public float DistortionStrength { get; set; }
        public float DistortionBlend { get; set; } = 0.5f;
        public float BumpScale { get; set; } = 1f;
        public bool IsLitMaterial { get; set; }
        public int RenderQueue { get; set; } = 3000;
    }

    private sealed class RendererInfo
    {
        public bool Enabled { get; set; } = true;
        public ParticleRenderMode RenderMode { get; set; } = ParticleRenderMode.Billboard;
        public ParticleRenderAlignment RenderAlignment { get; set; } = ParticleRenderAlignment.View;
        public ParticleSortMode SortMode { get; set; } = ParticleSortMode.None;
        public ParticleMeshDistribution MeshDistribution { get; set; } = ParticleMeshDistribution.UniformRandom;
        public NumVec4 MeshWeighting { get; set; } = NumVec4.One;
        public float CameraVelocityScale { get; set; }
        public float LengthScale { get; set; } = 2f;
        public float VelocityScale { get; set; }
        public float MinParticleSize { get; set; }
        public float MaxParticleSize { get; set; } = 0.5f;
        public float SortingFudge { get; set; }
        public uint SortingLayerID { get; set; }
        public float NormalDirection { get; set; } = 1f;
        public float ShadowBias { get; set; }
        public NumVec3 Pivot { get; set; } = NumVec3.Zero;
        public NumVec3 Flip { get; set; } = NumVec3.Zero;
        public bool AllowRoll { get; set; } = true;
        public bool FreeformStretching { get; set; }
        public bool RotateWithStretchDirection { get; set; } = true;
        public ParticleMaskInteraction MaskInteraction { get; set; } = ParticleMaskInteraction.None;
        public int SortingOrder { get; set; }
        public int RenderQueue { get; set; } = 3000;
        public string MaterialName { get; set; } = string.Empty;
        public string ShaderName { get; set; } = string.Empty;
        public ParticleBlendMode DetectedBlendMode { get; set; } = ParticleBlendMode.AlphaBlend;
        public NumVec4 MaterialTint { get; set; } = NumVec4.One;
        public string? TextureKey { get; set; }
        public string? BumpTextureKey { get; set; }
        public NumVec2 TextureScale { get; set; } = NumVec2.One;
        public NumVec2 TextureOffset { get; set; } = NumVec2.Zero;
        public bool IsDistortionOnly { get; set; }
        public bool SoftParticlesEnabled { get; set; }
        public float SoftParticleInvFade { get; set; } = 1f;
        public bool DistortionEnabled { get; set; }
        public float DistortionStrength { get; set; }
        public float DistortionBlend { get; set; } = 0.5f;
        public float BumpScale { get; set; } = 1f;
        public bool IsLitMaterial { get; set; }
        public MaterialExtractResult? TrailMaterial { get; set; }
        public ParticleMeshWireframe? MeshPreview { get; set; }
        public List<ParticleMeshWireframe> Meshes { get; } = new(4);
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
            return HasAnyParticleSystemInHierarchy(go, resolver);
        }

        if (obj.type == ClassIDType.PrefabInstance)
        {
            var rootGo = TryResolvePrefabRootGameObject(obj, resolver);
            return rootGo != null && HasAnyParticleSystemInHierarchy(rootGo, resolver);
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
        bool texturesTransferred = false;

        try
        {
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
                        var previewScale = SanitizeRootPreviewScale(localScale);
                        worldMatrix = BuildLocalMatrix(NumVec3.Zero, localRot, previewScale);
                    }
                }
                else if (TryFindTransform(ownerGo, resolver, out var tr) && tr != null)
                {
                    ExtractTransform(tr, out localPos, out localRot, out localScale);
                    var previewScale = SanitizeRootPreviewScale(localScale);
                    worldMatrix = BuildLocalMatrix(NumVec3.Zero, localRot, previewScale);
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
                resolver,
                ownerGo);

            var emitters = new List<ParticleEmitterSpec> { spec };
            var emitterSourceFiles = new List<SerializedFile?> { particleSystemObj.assetsFile };
            CollectReferencedSubEmitters(emitters, emitterSourceFiles, textures, meshCache, resolver);
            ResolveSubEmitterLinks(emitters, emitterSourceFiles, resolver);
            var doc = FinalizeDocument(
                title: name,
                sourceFileName: particleSystemObj.assetsFile?.fileName ?? string.Empty,
                emitters: emitters,
                textures: textures);
            texturesTransferred = true;
            return doc;
        }
        catch
        {
            if (!texturesTransferred)
            {
                DisposeTextures(textures);
            }

            throw;
        }
    }

    private static ParticleEffectDocument BuildOrphanRendererDocument(
        AsObject rendererObj,
        ParticleAssetResolver? resolver)
    {
        var textures = new Dictionary<string, SKBitmap>(StringComparer.Ordinal);
        var meshCache = new Dictionary<string, ParticleMeshWireframe?>(StringComparer.Ordinal);
        bool texturesTransferred = false;

        try
        {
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

            var doc = FinalizeDocument(
                title: name,
                sourceFileName: rendererObj.assetsFile?.fileName ?? string.Empty,
                emitters: new[] { spec },
                textures: textures);
            texturesTransferred = true;
            return doc;
        }
        catch
        {
            if (!texturesTransferred)
            {
                DisposeTextures(textures);
            }

            throw;
        }
    }

    private static ParticleEffectDocument BuildFromGameObjectHierarchy(
        GameObject rootGo,
        string sourceFileName,
        ParticleAssetResolver? resolver)
    {
        var textures = new Dictionary<string, SKBitmap>(StringComparer.Ordinal);
        var meshCache = new Dictionary<string, ParticleMeshWireframe?>(StringComparer.Ordinal);
        var emitters = new List<ParticleEmitterSpec>();
        var emitterSourceFiles = new List<SerializedFile?>();
        var visited = new HashSet<(SerializedFile?, long)>();
        bool texturesTransferred = false;

        try
        {
            var queue = new Queue<(GameObject Go, NumMat4 ParentWorld, bool ParentActive, bool IsRoot)>();
            queue.Enqueue((rootGo, NumMat4.Identity, true, true));

            while (queue.Count > 0)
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
                // If a scene-placed VFX root is authored at zero scale (animated up at runtime),
                // promote the root preview scale to unit scale so particles remain inspectable.
                NumMat4 worldMatrix = isRoot
                    ? BuildLocalMatrix(NumVec3.Zero, localRot, SanitizeRootPreviewScale(localScale))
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
                        resolver,
                        go);
                    emitters.Add(spec);
                    emitterSourceFiles.Add(psObj.assetsFile);
                }
                else if (psrObj != null && isRoot)
                {
                    var rInfo = ExtractRendererInfo(psrObj, textures, meshCache, resolver, go);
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
                    emitterSourceFiles.Add(psrObj.assetsFile);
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

            CollectReferencedSubEmitters(emitters, emitterSourceFiles, textures, meshCache, resolver);
            ResolveSubEmitterLinks(emitters, emitterSourceFiles, resolver);

            string title = !string.IsNullOrWhiteSpace(rootGo.m_Name)
                ? rootGo.m_Name
                : emitters.Count > 0 ? emitters[0].Name : $"GameObject_{rootGo.m_PathID}";

            var doc = FinalizeDocument(title, sourceFileName, emitters, textures);
            texturesTransferred = true;
            return doc;
        }
        catch
        {
            if (!texturesTransferred)
            {
                DisposeTextures(textures);
            }

            throw;
        }
    }

    private static void DisposeTextures(Dictionary<string, SKBitmap> textures)
    {
        foreach (var bmp in textures.Values)
        {
            bmp?.Dispose();
        }
        textures.Clear();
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
        ParticleAssetResolver? resolver,
        GameObject? ownerGo = null)
    {
        var rendererInfo = rendererObj != null
            ? ExtractRendererInfo(rendererObj, textures, meshCache, resolver, ownerGo)
            : new RendererInfo();

        var psFields = ReadFieldsWithFallback(psObj, resolver);
        if (psFields == null)
        {
            // Standalone URP, Built-in, and HDRP player builds strip ParticleSystem TypeTrees.
            // Parse the binary object directly across Unity 5.3 - 6000.x before falling back to a default cone.
            if (BinaryParticleSystemParser.TryParseParticleSystem(psObj, out var binPs) && binPs != null)
            {
                return BuildEmitterSpecFromBinary(
                    name,
                    goPathId,
                    psObj,
                    isActiveInHierarchy,
                    localPos,
                    localRot,
                    localScale,
                    worldMatrix,
                    binPs,
                    rendererInfo,
                    textures,
                    meshCache,
                    resolver);
            }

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
            rendererInfo,
            psObj.assetsFile,
            textures,
            meshCache,
            resolver);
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
            rInfo,
            ownerFile: null,
            textures: null,
            meshCache: null,
            resolver: null);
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
        RendererInfo rInfo,
        SerializedFile? ownerFile,
        Dictionary<string, SKBitmap>? textures,
        Dictionary<string, ParticleMeshWireframe?>? meshCache,
        ParticleAssetResolver? resolver)
    {
        // Main top-level fields
        float duration = MathF.Max(1e-4f, SanitizeFinite(ReadFloat(psFields, "lengthInSec", 5f), 5f));
        float simSpeed = HasKey(psFields, "simulationSpeed")
            ? MathF.Max(0f, SanitizeFinite(ReadFloat(psFields, "simulationSpeed", 1f), 1f))
            : MathF.Max(0f, SanitizeFinite(ReadFloat(psFields, "speed", 1f), 1f));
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

        int scalingMode = Math.Clamp(ReadInt(psFields, "scalingMode", 0), 0, 2);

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
        int maxParticles = Math.Max(0, ReadInt(initial, "maxNumParticles", 1000));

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
        float angleDegrees = Math.Clamp(SanitizeFinite(ReadFloat(shape, "angle", 25f), 25f), 0f, 90f);
        float length = MathF.Max(0f, SanitizeFinite(ReadFloat(shape, "length", 5f), 5f));
        float arcDegrees = Math.Clamp(SanitizeFinite(ReadMultiModeFloat(shape, "arc", 360f), 360f), 0f, 360f);
        float donutRadius = MathF.Max(0f, SanitizeFinite(ReadFloat(shape, "donutRadius", 0.2f), 0.2f));
        var shapePosition = ReadVector3(shape, "m_Position", NumVec3.Zero);
        var shapeRotation = ReadVector3(shape, "m_Rotation", NumVec3.Zero);
        NumVec3 shapeScale;
        if (HasKey(shape, "m_Scale"))
        {
            shapeScale = ReadVector3(shape, "m_Scale", NumVec3.One);
        }
        else if ((shapeType is ParticleShapeType.Box or ParticleShapeType.BoxShell or ParticleShapeType.BoxEdge)
            && (HasKey(shape, "boxX") || HasKey(shape, "boxY") || HasKey(shape, "boxZ")))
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

        int shapeMeshFid = 0; long shapeMeshPid = 0;
        int shapeMrFid = 0; long shapeMrPid = 0;
        int shapeSmrFid = 0; long shapeSmrPid = 0;
        int shapeSprFid = 0; long shapeSprPid = 0;
        int shapeSrFid = 0; long shapeSrPid = 0;
        if (shape != null)
        {
            TryReadPPtr(GetRaw(shape, "m_Mesh"), out shapeMeshFid, out shapeMeshPid);
            TryReadPPtr(GetRaw(shape, "m_MeshRenderer"), out shapeMrFid, out shapeMrPid);
            TryReadPPtr(GetRaw(shape, "m_SkinnedMeshRenderer"), out shapeSmrFid, out shapeSmrPid);
            TryReadPPtr(GetRaw(shape, "m_Sprite"), out shapeSprFid, out shapeSprPid);
            TryReadPPtr(GetRaw(shape, "m_SpriteRenderer"), out shapeSrFid, out shapeSrPid);
        }
        ResolveShapeAssets(
            ownerFile,
            shapeMeshFid, shapeMeshPid,
            shapeMrFid, shapeMrPid,
            shapeSmrFid, shapeSmrPid,
            shapeSprFid, shapeSprPid,
            shapeSrFid, shapeSrPid,
            meshCache,
            resolver,
            out var shapeMeshGeom,
            out var shapeSpriteGeom);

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
        ParticleMinMaxCurve scrollSpeedCurve = ParticleMinMaxCurve.FromConstant(0f);
        float scrollSpeed = 0f;
        if (noiseDict != null && TryGetValue(noiseDict, "scrollSpeed", out var scrollObj) && scrollObj != null)
        {
            scrollSpeedCurve = ParseMinMaxCurveOrFloat(scrollObj, 0f);
            scrollSpeed = scrollSpeedCurve.Evaluate(0f, 0.5f);
        }
        var noiseModule = new ParticleNoiseModule
        {
            Enabled = ReadBool(noiseDict, "enabled", false),
            SeparateAxes = ReadBool(noiseDict, "separateAxes", false),
            Frequency = MathF.Max(1e-4f, SanitizeFinite(ReadFloat(noiseDict, "frequency", 0.5f), 0.5f)),
            Strength = ParseMinMaxCurveField(noiseDict, "strength", 1f),
            StrengthY = HasKey(noiseDict, "strengthY") ? ParseMinMaxCurveField(noiseDict, "strengthY", 1f) : ParticleMinMaxCurve.FromConstant(1f),
            StrengthZ = HasKey(noiseDict, "strengthZ") ? ParseMinMaxCurveField(noiseDict, "strengthZ", 1f) : ParticleMinMaxCurve.FromConstant(1f),
            Damping = ReadBool(noiseDict, "damping", true),
            Octaves = Math.Max(1, ReadInt(noiseDict, "octaves", 1)),
            OctaveMultiplier = SanitizeFinite(ReadFloat(noiseDict, "octaveMultiplier", 0.5f), 0.5f),
            OctaveScale = SanitizeFinite(ReadFloat(noiseDict, "octaveScale", 2f), 2f),
            ScrollSpeed = SanitizeFinite(scrollSpeed, 0f),
            ScrollSpeedCurve = scrollSpeedCurve,
            PositionAmount = HasKey(noiseDict, "positionAmount") ? ParseMinMaxCurveField(noiseDict, "positionAmount", 1f) : ParticleMinMaxCurve.FromConstant(1f),
            RotationAmount = HasKey(noiseDict, "rotationAmount") ? ParseMinMaxCurveField(noiseDict, "rotationAmount", 0f) : ParticleMinMaxCurve.FromConstant(0f),
            SizeAmount = HasKey(noiseDict, "sizeAmount") ? ParseMinMaxCurveField(noiseDict, "sizeAmount", 0f) : ParticleMinMaxCurve.FromConstant(0f)
        };

        // UVModule
        var uvDict = GetDict(psFields, "UVModule");
        int uvModeRaw = ReadInt(uvDict, "mode", 0);
        int uvTimeModeRaw = ReadInt(uvDict, "timeMode", 0);
        int uvRowModeRaw = HasKey(uvDict, "rowMode")
            ? ReadInt(uvDict, "rowMode", 0)
            : (ReadBool(uvDict, "randomRow", false) ? (int)ParticleUvRowMode.Random : (int)ParticleUvRowMode.Custom);
        var uvSprites = ParseUvSprites(uvDict, ownerFile, textures, resolver);
        var uvModule = new ParticleUvModule
        {
            Enabled = ReadBool(uvDict, "enabled", false),
            Mode = Enum.IsDefined(typeof(ParticleUvMode), uvModeRaw) ? (ParticleUvMode)uvModeRaw : ParticleUvMode.Grid,
            TimeMode = Enum.IsDefined(typeof(ParticleUvTimeMode), uvTimeModeRaw) ? (ParticleUvTimeMode)uvTimeModeRaw : ParticleUvTimeMode.Lifetime,
            Fps = MathF.Max(0f, SanitizeFinite(ReadFloat(uvDict, "fps", 30f), 30f)),
            SpeedRange = ReadVector2OrDefault(uvDict, "speedRange", new NumVec2(0f, 1f)),
            TilesX = Math.Max(1, ReadInt(uvDict, "tilesX", 1)),
            TilesY = Math.Max(1, ReadInt(uvDict, "tilesY", 1)),
            AnimationType = ReadInt(uvDict, "animationType", 0),
            RowMode = Enum.IsDefined(typeof(ParticleUvRowMode), uvRowModeRaw) ? (ParticleUvRowMode)uvRowModeRaw : ParticleUvRowMode.Custom,
            RowIndex = Math.Max(0, ReadInt(uvDict, "rowIndex", 0)),
            Cycles = MathF.Max(0f, SanitizeFinite(ReadFloat(uvDict, "cycles", 1f), 1f)),
            UvChannelMask = ReadInt(uvDict, "uvChannelMask", -1),
            FlipU = Math.Clamp(SanitizeFinite(ReadFloat(uvDict, "flipU", 0f), 0f), 0f, 1f),
            FlipV = Math.Clamp(SanitizeFinite(ReadFloat(uvDict, "flipV", 0f), 0f), 0f, 1f),
            FrameOverTime = ParseMinMaxCurveField(uvDict, "frameOverTime", 0f),
            StartFrame = ParseMinMaxCurveField(uvDict, "startFrame", 0f),
            Sprites = uvSprites
        };

        // CollisionModule, TriggerModule, LightsModule
        var collisionModule = ParseCollisionModule(GetDict(psFields, "CollisionModule"), ownerFile, resolver);
        var triggerModule = ParseTriggerModule(GetDict(psFields, "TriggerModule"), ownerFile, resolver);
        var lightsModule = ParseLightsModule(GetDict(psFields, "LightsModule"));

        // TrailModule
        var trailModule = AttachTrailMaterial(ParseTrailModule(GetDict(psFields, "TrailModule")), rInfo.TrailMaterial);

        // SubModule
        var subModule = ParseSubModule(GetDict(psFields, "SubModule"));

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
            usedStrippedFallback: false,
            trailModule: trailModule,
            subModule: subModule);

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
            ScalingMode = scalingMode,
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
            ShapeMeshFileId = shapeMeshFid,
            ShapeMeshPathId = shapeMeshPid,
            ShapeMeshRendererFileId = shapeMrFid,
            ShapeMeshRendererPathId = shapeMrPid,
            ShapeSkinnedMeshRendererFileId = shapeSmrFid,
            ShapeSkinnedMeshRendererPathId = shapeSmrPid,
            ShapeSpriteFileId = shapeSprFid,
            ShapeSpritePathId = shapeSprPid,
            ShapeSpriteRendererFileId = shapeSrFid,
            ShapeSpriteRendererPathId = shapeSrPid,
            ShapeMesh = shapeMeshGeom,
            ShapeSprite = shapeSpriteGeom,

            Velocity = velocityModule,
            ClampVelocity = clampVelocityModule,
            Force = forceModule,
            ColorOverLifetime = colorModule,
            SizeOverLifetime = sizeModule,
            RotationOverLifetime = rotModule,
            Noise = noiseModule,
            TextureSheetAnimation = uvModule,
            Collision = collisionModule,
            Trigger = triggerModule,
            Lights = lightsModule,
            Trails = trailModule,
            SubEmitters = subModule,

            RenderMode = rInfo.RenderMode,
            RenderAlignment = rInfo.RenderAlignment,
            SortMode = rInfo.SortMode,
            MeshDistribution = rInfo.MeshDistribution,
            MeshWeighting = rInfo.MeshWeighting,
            CameraVelocityScale = rInfo.CameraVelocityScale,
            LengthScale = rInfo.LengthScale,
            VelocityScale = rInfo.VelocityScale,
            MinParticleSize = rInfo.MinParticleSize,
            MaxParticleSize = rInfo.MaxParticleSize,
            SortingFudge = rInfo.SortingFudge,
            SortingLayerID = rInfo.SortingLayerID,
            NormalDirection = rInfo.NormalDirection,
            ShadowBias = rInfo.ShadowBias,
            Pivot = rInfo.Pivot,
            Flip = rInfo.Flip,
            AllowRoll = rInfo.AllowRoll,
            FreeformStretching = rInfo.FreeformStretching,
            RotateWithStretchDirection = rInfo.RotateWithStretchDirection,
            MaskInteraction = rInfo.MaskInteraction,
            SortingOrder = rInfo.SortingOrder,
            RenderQueue = rInfo.RenderQueue,
            MaterialName = rInfo.MaterialName,
            ShaderName = rInfo.ShaderName,
            DetectedBlendMode = rInfo.DetectedBlendMode,
            MaterialTint = rInfo.MaterialTint,
            TextureKey = rInfo.TextureKey,
            BumpTextureKey = rInfo.BumpTextureKey,
            TextureScale = rInfo.TextureScale,
            TextureOffset = rInfo.TextureOffset,
            IsDistortionOnly = rInfo.IsDistortionOnly,
            SoftParticlesEnabled = rInfo.SoftParticlesEnabled,
            SoftParticleInvFade = rInfo.SoftParticleInvFade,
            DistortionEnabled = rInfo.DistortionEnabled,
            DistortionStrength = rInfo.DistortionStrength,
            DistortionBlend = rInfo.DistortionBlend,
            BumpScale = rInfo.BumpScale,
            IsLitMaterial = rInfo.IsLitMaterial,
            MeshPreview = rInfo.MeshPreview,
            Meshes = rInfo.Meshes.ToArray(),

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

            Duration = MathF.Max(1e-4f, SanitizeFinite(duration, 5f)),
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
            MaxParticles = Math.Max(1, (int)MathF.Ceiling(rate.EstimateMaxValue() * 2.4f)),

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
            RenderAlignment = rendererInfo.RenderAlignment,
            SortMode = rendererInfo.SortMode,
            MeshDistribution = rendererInfo.MeshDistribution,
            MeshWeighting = rendererInfo.MeshWeighting,
            CameraVelocityScale = rendererInfo.CameraVelocityScale,
            LengthScale = rendererInfo.LengthScale,
            VelocityScale = rendererInfo.VelocityScale,
            MinParticleSize = rendererInfo.MinParticleSize,
            MaxParticleSize = rendererInfo.MaxParticleSize,
            SortingFudge = rendererInfo.SortingFudge,
            SortingLayerID = rendererInfo.SortingLayerID,
            NormalDirection = rendererInfo.NormalDirection,
            ShadowBias = rendererInfo.ShadowBias,
            Pivot = rendererInfo.Pivot,
            Flip = rendererInfo.Flip,
            AllowRoll = rendererInfo.AllowRoll,
            FreeformStretching = rendererInfo.FreeformStretching,
            RotateWithStretchDirection = rendererInfo.RotateWithStretchDirection,
            MaskInteraction = rendererInfo.MaskInteraction,
            SortingOrder = rendererInfo.SortingOrder,
            RenderQueue = rendererInfo.RenderQueue,
            MaterialName = rendererInfo.MaterialName,
            ShaderName = rendererInfo.ShaderName,
            DetectedBlendMode = rendererInfo.DetectedBlendMode,
            MaterialTint = rendererInfo.MaterialTint,
            TextureKey = rendererInfo.TextureKey,
            BumpTextureKey = rendererInfo.BumpTextureKey,
            TextureScale = rendererInfo.TextureScale,
            TextureOffset = rendererInfo.TextureOffset,
            IsDistortionOnly = rendererInfo.IsDistortionOnly,
            SoftParticlesEnabled = rendererInfo.SoftParticlesEnabled,
            SoftParticleInvFade = rendererInfo.SoftParticleInvFade,
            DistortionEnabled = rendererInfo.DistortionEnabled,
            DistortionStrength = rendererInfo.DistortionStrength,
            DistortionBlend = rendererInfo.DistortionBlend,
            BumpScale = rendererInfo.BumpScale,
            IsLitMaterial = rendererInfo.IsLitMaterial,
            MeshPreview = rendererInfo.MeshPreview,
            Meshes = rendererInfo.Meshes.ToArray(),
            ModuleSummary = summary
        };
    }

    private static ParticleEmitterSpec BuildEmitterSpecFromBinary(
        string name,
        long goPathId,
        AsObject psObj,
        bool isActiveInHierarchy,
        NumVec3 localPos,
        NumQuat localRot,
        NumVec3 localScale,
        NumMat4 worldMatrix,
        BinaryParticleSystemParser.ParsedBinaryParticleSystem binPs,
        RendererInfo rInfo,
        Dictionary<string, SKBitmap> textures,
        Dictionary<string, ParticleMeshWireframe?> meshCache,
        ParticleAssetResolver? resolver)
    {
        var ownerFile = psObj.assetsFile;
        var trails = AttachTrailMaterial(binPs.Trails, rInfo.TrailMaterial);

        ResolveShapeAssets(
            ownerFile,
            binPs.ShapeMeshPPtr?.m_FileID ?? 0, binPs.ShapeMeshPPtr?.m_PathID ?? 0L,
            binPs.ShapeMeshRendererPPtr?.m_FileID ?? 0, binPs.ShapeMeshRendererPPtr?.m_PathID ?? 0L,
            binPs.ShapeSkinnedMeshRendererPPtr?.m_FileID ?? 0, binPs.ShapeSkinnedMeshRendererPPtr?.m_PathID ?? 0L,
            binPs.ShapeSpritePPtr?.m_FileID ?? 0, binPs.ShapeSpritePPtr?.m_PathID ?? 0L,
            binPs.ShapeSpriteRendererPPtr?.m_FileID ?? 0, binPs.ShapeSpriteRendererPPtr?.m_PathID ?? 0L,
            meshCache,
            resolver,
            out var shapeMeshGeom,
            out var shapeSpriteGeom);

        var uvModule = binPs.TextureSheetAnimation;
        if (binPs.UvSpritePPtrs.Length > 0 && ownerFile != null)
        {
            var resolvedSprites = ResolveUvSpritePPtrs(binPs.UvSpritePPtrs, ownerFile, textures, resolver);
            uvModule = new ParticleUvModule
            {
                Enabled = uvModule.Enabled,
                Mode = uvModule.Mode,
                TimeMode = uvModule.TimeMode,
                Fps = uvModule.Fps,
                SpeedRange = uvModule.SpeedRange,
                TilesX = uvModule.TilesX,
                TilesY = uvModule.TilesY,
                AnimationType = uvModule.AnimationType,
                RowMode = uvModule.RowMode,
                RowIndex = uvModule.RowIndex,
                Cycles = uvModule.Cycles,
                UvChannelMask = uvModule.UvChannelMask,
                FlipU = uvModule.FlipU,
                FlipV = uvModule.FlipV,
                FrameOverTime = uvModule.FrameOverTime,
                StartFrame = uvModule.StartFrame,
                Sprites = resolvedSprites
            };
        }

        var collisionModule = binPs.Collision;
        if (binPs.CollisionPlanePPtrs.Length > 0 && ownerFile != null)
        {
            var planes = ResolveCollisionPlanes(binPs.CollisionPlanePPtrs, ownerFile, resolver);
            collisionModule = new ParticleCollisionModule
            {
                Enabled = collisionModule.Enabled,
                Type = collisionModule.Type,
                Mode = collisionModule.Mode,
                Dampen = collisionModule.Dampen,
                Bounce = collisionModule.Bounce,
                LifetimeLoss = collisionModule.LifetimeLoss,
                MinKillSpeed = collisionModule.MinKillSpeed,
                MaxKillSpeed = collisionModule.MaxKillSpeed,
                RadiusScale = collisionModule.RadiusScale,
                SendCollisionMessages = collisionModule.SendCollisionMessages,
                CollidesWithDynamic = collisionModule.CollidesWithDynamic,
                InteriorCollisions = collisionModule.InteriorCollisions,
                Planes = planes
            };
        }

        var triggerModule = binPs.Trigger;
        if (binPs.TriggerColliderPPtrs.Length > 0 && ownerFile != null)
        {
            var volumes = ResolveTriggerVolumes(binPs.TriggerColliderPPtrs, ownerFile, resolver);
            triggerModule = new ParticleTriggerModule
            {
                Enabled = triggerModule.Enabled,
                Inside = triggerModule.Inside,
                Outside = triggerModule.Outside,
                Enter = triggerModule.Enter,
                Exit = triggerModule.Exit,
                RadiusScale = triggerModule.RadiusScale,
                Colliders = volumes
            };
        }

        string summary = ParticleEmitterSpec.BuildModuleSummary(
            binPs.ShapeEnabled,
            binPs.ShapeType,
            binPs.EmissionEnabled,
            binPs.RateOverTime,
            binPs.Bursts,
            binPs.ColorOverLifetime,
            binPs.SizeOverLifetime,
            binPs.RotationOverLifetime,
            binPs.Velocity,
            binPs.Force,
            binPs.Noise,
            uvModule,
            rInfo.RenderMode,
            rInfo.DetectedBlendMode,
            usedStrippedFallback: false,
            trailModule: trails,
            subModule: binPs.SubEmitters);

        return new ParticleEmitterSpec
        {
            Name = name,
            GameObjectPathId = goPathId,
            ParticleSystemPathId = psObj.m_PathID,
            IsActiveInHierarchy = isActiveInHierarchy,
            IsRendererEnabled = rInfo.Enabled,
            UsedStrippedFallback = false,
            LocalPosition = localPos,
            LocalRotation = localRot,
            LocalScale = localScale,
            WorldMatrix = worldMatrix,

            Duration = binPs.Duration,
            SimulationSpeed = binPs.SimulationSpeed,
            Looping = binPs.Looping,
            Prewarm = binPs.Prewarm,
            PlayOnAwake = binPs.PlayOnAwake,
            StartDelay = binPs.StartDelay,
            StartLifetime = binPs.StartLifetime,
            StartSpeed = binPs.StartSpeed,
            Size3D = binPs.Size3D,
            StartSizeX = binPs.StartSizeX,
            StartSizeY = binPs.StartSizeY,
            StartSizeZ = binPs.StartSizeZ,
            Rotation3D = binPs.Rotation3D,
            StartRotationX = binPs.StartRotationX,
            StartRotationY = binPs.StartRotationY,
            StartRotationZ = binPs.StartRotationZ,
            StartColor = binPs.StartColor,
            GravityModifier = binPs.GravityModifier,
            WorldSimulationSpace = binPs.WorldSimulationSpace,
            ScalingMode = binPs.ScalingMode,
            MaxParticles = binPs.MaxParticles,
            RandomSeed = binPs.RandomSeed,
            AutoRandomSeed = binPs.AutoRandomSeed,

            EmissionEnabled = binPs.EmissionEnabled,
            RateOverTime = binPs.RateOverTime,
            RateOverDistance = binPs.RateOverDistance,
            Bursts = binPs.Bursts,

            ShapeEnabled = binPs.ShapeEnabled,
            ShapeType = binPs.ShapeType,
            Radius = binPs.Radius,
            RadiusThickness = binPs.RadiusThickness,
            AngleDegrees = binPs.AngleDegrees,
            Length = binPs.Length,
            ArcDegrees = binPs.ArcDegrees,
            DonutRadius = binPs.DonutRadius,
            ShapePosition = binPs.ShapePosition,
            ShapeRotationDegrees = binPs.ShapeRotationDegrees,
            ShapeScale = binPs.ShapeScale,
            BoxThickness = binPs.BoxThickness,
            RandomDirectionAmount = binPs.RandomDirectionAmount,
            SphericalDirectionAmount = binPs.SphericalDirectionAmount,
            RandomPositionAmount = binPs.RandomPositionAmount,
            ShapeMeshFileId = binPs.ShapeMeshPPtr?.m_FileID ?? 0,
            ShapeMeshPathId = binPs.ShapeMeshPPtr?.m_PathID ?? 0L,
            ShapeMeshRendererFileId = binPs.ShapeMeshRendererPPtr?.m_FileID ?? 0,
            ShapeMeshRendererPathId = binPs.ShapeMeshRendererPPtr?.m_PathID ?? 0L,
            ShapeSkinnedMeshRendererFileId = binPs.ShapeSkinnedMeshRendererPPtr?.m_FileID ?? 0,
            ShapeSkinnedMeshRendererPathId = binPs.ShapeSkinnedMeshRendererPPtr?.m_PathID ?? 0L,
            ShapeSpriteFileId = binPs.ShapeSpritePPtr?.m_FileID ?? 0,
            ShapeSpritePathId = binPs.ShapeSpritePPtr?.m_PathID ?? 0L,
            ShapeSpriteRendererFileId = binPs.ShapeSpriteRendererPPtr?.m_FileID ?? 0,
            ShapeSpriteRendererPathId = binPs.ShapeSpriteRendererPPtr?.m_PathID ?? 0L,
            ShapeMesh = shapeMeshGeom,
            ShapeSprite = shapeSpriteGeom,

            Velocity = binPs.Velocity,
            ClampVelocity = binPs.ClampVelocity,
            Force = binPs.Force,
            ColorOverLifetime = binPs.ColorOverLifetime,
            SizeOverLifetime = binPs.SizeOverLifetime,
            RotationOverLifetime = binPs.RotationOverLifetime,
            Noise = binPs.Noise,
            TextureSheetAnimation = uvModule,
            Collision = collisionModule,
            Trigger = triggerModule,
            Lights = binPs.Lights,
            Trails = trails,
            SubEmitters = binPs.SubEmitters,

            RenderMode = rInfo.RenderMode,
            RenderAlignment = rInfo.RenderAlignment,
            SortMode = rInfo.SortMode,
            MeshDistribution = rInfo.MeshDistribution,
            MeshWeighting = rInfo.MeshWeighting,
            CameraVelocityScale = rInfo.CameraVelocityScale,
            LengthScale = rInfo.LengthScale,
            VelocityScale = rInfo.VelocityScale,
            MinParticleSize = rInfo.MinParticleSize,
            MaxParticleSize = rInfo.MaxParticleSize,
            SortingFudge = rInfo.SortingFudge,
            SortingLayerID = rInfo.SortingLayerID,
            NormalDirection = rInfo.NormalDirection,
            ShadowBias = rInfo.ShadowBias,
            Pivot = rInfo.Pivot,
            Flip = rInfo.Flip,
            AllowRoll = rInfo.AllowRoll,
            FreeformStretching = rInfo.FreeformStretching,
            RotateWithStretchDirection = rInfo.RotateWithStretchDirection,
            MaskInteraction = rInfo.MaskInteraction,
            SortingOrder = rInfo.SortingOrder,
            RenderQueue = rInfo.RenderQueue,
            MaterialName = rInfo.MaterialName,
            ShaderName = rInfo.ShaderName,
            DetectedBlendMode = rInfo.DetectedBlendMode,
            MaterialTint = rInfo.MaterialTint,
            TextureKey = rInfo.TextureKey,
            BumpTextureKey = rInfo.BumpTextureKey,
            TextureScale = rInfo.TextureScale,
            TextureOffset = rInfo.TextureOffset,
            IsDistortionOnly = rInfo.IsDistortionOnly,
            SoftParticlesEnabled = rInfo.SoftParticlesEnabled,
            SoftParticleInvFade = rInfo.SoftParticleInvFade,
            DistortionEnabled = rInfo.DistortionEnabled,
            DistortionStrength = rInfo.DistortionStrength,
            DistortionBlend = rInfo.DistortionBlend,
            BumpScale = rInfo.BumpScale,
            IsLitMaterial = rInfo.IsLitMaterial,
            MeshPreview = rInfo.MeshPreview,
            Meshes = rInfo.Meshes.ToArray(),

            ModuleSummary = summary
        };
    }

    private static RendererInfo ExtractRendererInfo(
        AsObject rendererObj,
        Dictionary<string, SKBitmap> textures,
        Dictionary<string, ParticleMeshWireframe?> meshCache,
        ParticleAssetResolver? resolver,
        GameObject? ownerGo = null)
    {
        var info = new RendererInfo();
        var fields = ReadFieldsWithFallback(rendererObj, resolver);

        Material? material = null;
        Material? trailMaterial = null;
        Mesh? mesh = null;
        var resolvedMeshes = new List<Mesh>(4);

        if (fields != null)
        {
            PopulateRendererInfoFromDict(fields, info);

            // Resolve m_Materials[0] (particle material) and m_Materials[1] (trail material)
            if (TryGetValue(fields, "m_Materials", out var matsObj) && matsObj is IList matsList)
            {
                if (matsList.Count > 0 && TryReadPPtr(matsList[0], out int fid0, out long pid0))
                {
                    if (ResolvePPtr(rendererObj.assetsFile, fid0, pid0, resolver) is Material m0)
                    {
                        material = m0;
                    }
                }
                if (matsList.Count > 1 && TryReadPPtr(matsList[1], out int fid1, out long pid1))
                {
                    if (ResolvePPtr(rendererObj.assetsFile, fid1, pid1, resolver) is Material m1)
                    {
                        trailMaterial = m1;
                    }
                }
                if (material == null && info.RenderMode != ParticleRenderMode.None)
                {
                    for (int i = 1; i < matsList.Count; i++)
                    {
                        if (TryReadPPtr(matsList[i], out int fid, out long pid)
                            && ResolvePPtr(rendererObj.assetsFile, fid, pid, resolver) is Material mFallback)
                        {
                            material = mFallback;
                            break;
                        }
                    }
                }
            }

            if (info.RenderMode == ParticleRenderMode.Mesh)
            {
                foreach (var meshKey in new[] { "m_Mesh", "m_Mesh1", "m_Mesh2", "m_Mesh3" })
                {
                    if (TryGetValue(fields, meshKey, out var meshPtrObj) && TryReadPPtr(meshPtrObj, out int fid, out long pid))
                    {
                        if (ResolvePPtr(rendererObj.assetsFile, fid, pid, resolver) is Mesh m)
                        {
                            mesh ??= m;
                            resolvedMeshes.Add(m);
                        }
                    }
                }
            }
        }
        else if (BinaryParticleSystemParser.TryParseParticleSystemRenderer(rendererObj, out var parsedRenderer) && parsedRenderer != null)
        {
            info.Enabled = parsedRenderer.Enabled;
            info.SortingLayerID = parsedRenderer.SortingLayerID;
            info.SortingOrder = parsedRenderer.SortingOrder;
            info.RenderMode = parsedRenderer.RenderMode;
            info.RenderAlignment = parsedRenderer.RenderAlignment;
            info.SortMode = parsedRenderer.SortMode;
            info.MeshDistribution = parsedRenderer.MeshDistribution;
            info.MeshWeighting = parsedRenderer.MeshWeightings;
            info.CameraVelocityScale = parsedRenderer.CameraVelocityScale;
            info.LengthScale = parsedRenderer.LengthScale;
            info.VelocityScale = parsedRenderer.VelocityScale;
            info.MinParticleSize = parsedRenderer.MinParticleSize;
            info.MaxParticleSize = parsedRenderer.MaxParticleSize;
            info.SortingFudge = parsedRenderer.SortingFudge;
            info.NormalDirection = parsedRenderer.NormalDirection;
            info.ShadowBias = parsedRenderer.ShadowBias;
            info.Pivot = parsedRenderer.Pivot;
            info.Flip = parsedRenderer.Flip;
            info.AllowRoll = parsedRenderer.AllowRoll;
            info.FreeformStretching = parsedRenderer.FreeformStretching;
            info.RotateWithStretchDirection = parsedRenderer.RotateWithStretchDirection;
            info.MaskInteraction = parsedRenderer.MaskInteraction;

            if (parsedRenderer.Materials.Length > 0 && parsedRenderer.Materials[0] is { IsNull: false } mp0)
            {
                if (ResolvePPtr(rendererObj.assetsFile, mp0.m_FileID, mp0.m_PathID, resolver) is Material m0)
                {
                    material = m0;
                }
            }
            if (parsedRenderer.Materials.Length > 1 && parsedRenderer.Materials[1] is { IsNull: false } mp1)
            {
                if (ResolvePPtr(rendererObj.assetsFile, mp1.m_FileID, mp1.m_PathID, resolver) is Material m1)
                {
                    trailMaterial = m1;
                }
            }
            if (material == null && info.RenderMode != ParticleRenderMode.None)
            {
                for (int i = 1; i < parsedRenderer.Materials.Length; i++)
                {
                    var matPtr = parsedRenderer.Materials[i];
                    if (matPtr != null && !matPtr.IsNull
                        && ResolvePPtr(rendererObj.assetsFile, matPtr.m_FileID, matPtr.m_PathID, resolver) is Material mFallback)
                    {
                        material = mFallback;
                        break;
                    }
                }
            }

            if (info.RenderMode == ParticleRenderMode.Mesh)
            {
                for (int i = 0; i < parsedRenderer.Meshes.Length; i++)
                {
                    var meshPtr = parsedRenderer.Meshes[i];
                    if (meshPtr != null && !meshPtr.IsNull
                        && ResolvePPtr(rendererObj.assetsFile, meshPtr.m_FileID, meshPtr.m_PathID, resolver) is Mesh m)
                    {
                        mesh ??= m;
                        resolvedMeshes.Add(m);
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
                if (binRenderer.m_Materials.Length > 0 && binRenderer.m_Materials[0] is { IsNull: false } bp0)
                {
                    if (ResolvePPtr(rendererObj.assetsFile, bp0.m_FileID, bp0.m_PathID, resolver) is Material m0)
                    {
                        material = m0;
                    }
                }
                if (binRenderer.m_Materials.Length > 1 && binRenderer.m_Materials[1] is { IsNull: false } bp1)
                {
                    if (ResolvePPtr(rendererObj.assetsFile, bp1.m_FileID, bp1.m_PathID, resolver) is Material m1)
                    {
                        trailMaterial = m1;
                    }
                }
                if (material == null)
                {
                    for (int i = 1; i < binRenderer.m_Materials.Length; i++)
                    {
                        var matPtr = binRenderer.m_Materials[i];
                        if (matPtr != null && !matPtr.IsNull
                            && ResolvePPtr(rendererObj.assetsFile, matPtr.m_FileID, matPtr.m_PathID, resolver) is Material mFallback)
                        {
                            material = mFallback;
                            break;
                        }
                    }
                }
            }
        }

        if (material != null)
        {
            var extracted = ExtractMaterialResult(material, textures, resolver, isTrailMaterial: false);
            info.MaterialName = extracted.MaterialName;
            info.ShaderName = extracted.ShaderName;
            info.DetectedBlendMode = extracted.DetectedBlendMode;
            info.MaterialTint = extracted.MaterialTint;
            info.TextureKey = extracted.TextureKey;
            info.BumpTextureKey = extracted.BumpTextureKey;
            info.TextureScale = extracted.TextureScale;
            info.TextureOffset = extracted.TextureOffset;
            info.IsDistortionOnly = extracted.IsDistortionOnly;
            info.SoftParticlesEnabled = extracted.SoftParticlesEnabled;
            info.SoftParticleInvFade = extracted.SoftParticleInvFade;
            info.DistortionEnabled = extracted.DistortionEnabled;
            info.DistortionStrength = extracted.DistortionStrength;
            info.DistortionBlend = extracted.DistortionBlend;
            info.BumpScale = extracted.BumpScale;
            info.IsLitMaterial = extracted.IsLitMaterial;
            info.RenderQueue = extracted.RenderQueue;
        }

        if (trailMaterial != null)
        {
            info.TrailMaterial = ExtractMaterialResult(trailMaterial, textures, resolver, isTrailMaterial: true);
        }

        if (mesh == null && info.RenderMode == ParticleRenderMode.Mesh && ownerGo != null)
        {
            mesh = TryResolveMeshFromOwnerGameObject(ownerGo, resolver);
            if (mesh != null)
            {
                resolvedMeshes.Add(mesh);
            }
        }

        for (int i = 0; i < resolvedMeshes.Count; i++)
        {
            var m = resolvedMeshes[i];
            string meshCacheKey = $"{m.assetsFile?.fileName ?? string.Empty}:{m.m_PathID}";
            if (!meshCache.TryGetValue(meshCacheKey, out var wireframe))
            {
                wireframe = ExtractMeshWireframe(m);
                meshCache[meshCacheKey] = wireframe;
            }
            if (wireframe != null)
            {
                info.Meshes.Add(wireframe);
                info.MeshPreview ??= wireframe;
            }
        }

        if (info.RenderMode == ParticleRenderMode.Mesh && (info.MeshPreview == null || info.MeshPreview.TriangleIndices.Length < 3))
        {
            var fallbackMesh = CreateFallbackMeshParticleGeometry();
            info.MeshPreview = fallbackMesh;
            info.Meshes.Add(fallbackMesh);
        }

        return info;
    }

    private static void PopulateRendererInfoFromDict(OrderedDictionary fields, RendererInfo info)
    {
        info.Enabled = ReadBool(fields, "m_Enabled", true);
        info.SortingLayerID = ReadUInt(fields, "m_SortingLayerID", 0u);
        info.SortingOrder = ReadInt(fields, "m_SortingOrder", 0);

        int renderModeRaw = ReadInt(fields, "m_RenderMode", (int)ParticleRenderMode.Billboard);
        info.RenderMode = Enum.IsDefined(typeof(ParticleRenderMode), renderModeRaw)
            ? (ParticleRenderMode)renderModeRaw
            : ParticleRenderMode.Billboard;

        int alignmentRaw = ReadInt(fields, "m_RenderAlignment", (int)ParticleRenderAlignment.View);
        info.RenderAlignment = Enum.IsDefined(typeof(ParticleRenderAlignment), alignmentRaw)
            ? (ParticleRenderAlignment)alignmentRaw
            : ParticleRenderAlignment.View;

        int sortModeRaw = ReadInt(fields, "m_SortMode", (int)ParticleSortMode.None);
        info.SortMode = Enum.IsDefined(typeof(ParticleSortMode), sortModeRaw)
            ? (ParticleSortMode)sortModeRaw
            : ParticleSortMode.None;

        int meshDistRaw = ReadInt(fields, "m_MeshDistribution", (int)ParticleMeshDistribution.UniformRandom);
        info.MeshDistribution = Enum.IsDefined(typeof(ParticleMeshDistribution), meshDistRaw)
            ? (ParticleMeshDistribution)meshDistRaw
            : ParticleMeshDistribution.UniformRandom;

        info.MeshWeighting = new NumVec4(
            MathF.Max(0f, SanitizeFinite(ReadFloat(fields, "m_MeshWeighting", 1f), 1f)),
            MathF.Max(0f, SanitizeFinite(ReadFloat(fields, "m_MeshWeighting1", 1f), 1f)),
            MathF.Max(0f, SanitizeFinite(ReadFloat(fields, "m_MeshWeighting2", 1f), 1f)),
            MathF.Max(0f, SanitizeFinite(ReadFloat(fields, "m_MeshWeighting3", 1f), 1f)));

        int maskRaw = ReadInt(fields, "m_MaskInteraction", (int)ParticleMaskInteraction.None);
        info.MaskInteraction = Enum.IsDefined(typeof(ParticleMaskInteraction), maskRaw)
            ? (ParticleMaskInteraction)maskRaw
            : ParticleMaskInteraction.None;

        info.CameraVelocityScale = SanitizeFinite(ReadFloat(fields, "m_CameraVelocityScale", 0f), 0f);
        info.LengthScale = SanitizeFinite(ReadFloat(fields, "m_LengthScale", 2f), 2f);
        info.VelocityScale = SanitizeFinite(ReadFloat(fields, "m_VelocityScale", 0f), 0f);
        info.MinParticleSize = MathF.Max(0f, SanitizeFinite(ReadFloat(fields, "m_MinParticleSize", 0f), 0f));
        info.MaxParticleSize = MathF.Max(0f, SanitizeFinite(ReadFloat(fields, "m_MaxParticleSize", 0.5f), 0.5f));
        info.SortingFudge = SanitizeFinite(ReadFloat(fields, "m_SortingFudge", 0f), 0f);
        info.NormalDirection = Math.Clamp(SanitizeFinite(ReadFloat(fields, "m_NormalDirection", 1f), 1f), 0f, 1f);
        info.ShadowBias = SanitizeFinite(ReadFloat(fields, "m_ShadowBias", 0f), 0f);
        info.Pivot = ReadVector3(fields, "m_Pivot", NumVec3.Zero);
        info.Flip = ReadVector3(fields, "m_Flip", NumVec3.Zero);
        info.AllowRoll = ReadBool(fields, "m_AllowRoll", true);
        info.FreeformStretching = ReadBool(fields, "m_FreeformStretching", false);
        info.RotateWithStretchDirection = ReadBool(fields, "m_RotateWithStretchDirection", true);
    }

    private static MaterialExtractResult ExtractMaterialResult(
        Material material,
        Dictionary<string, SKBitmap> textures,
        ParticleAssetResolver? resolver,
        bool isTrailMaterial = false)
    {
        var info = new MaterialExtractResult
        {
            MaterialName = material.m_Name ?? string.Empty
        };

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
        info.RenderQueue = material.m_CustomRenderQueue >= 0 ? material.m_CustomRenderQueue : 3000;
        PopulateMaterialShaderEffects(material, info.ShaderName, shader, info, textures, resolver);

        var props = material.m_SavedProperties;
        if (props == null)
        {
            return info;
        }

        // Extract main texture, optional silhouette alpha-mask texture, and optional dissolve texture
        string? mainSlotName = null;
        UnityTexEnv? mainTexEnv = null;
        Texture2D? mainTex2D = null;
        bool mainFromPrimaryColorSlot = false;

        string? alphaSlotName = null;
        UnityTexEnv? alphaTexEnv = null;
        Texture2D? alphaTex2D = null;

        string? dissolveSlotName = null;
        UnityTexEnv? dissolveTexEnv = null;
        Texture2D? dissolveTex2D = null;

        if (props.m_TexEnvs is { Length: > 0 } texEnvs)
        {
            for (int p = 0; p < PriorityTexturePropertyNames.Length && mainTex2D == null; p++)
            {
                string key = PriorityTexturePropertyNames[p];
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (string.Equals(texEnvs[i].Key, key, StringComparison.OrdinalIgnoreCase)
                        && texEnvs[i].Value?.m_Texture is { IsNull: false } texPtr)
                    {
                        var resolved = ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver);
                        if (resolved is Texture2D t2d && !Is1DRampTexture(t2d))
                        {
                            mainSlotName = texEnvs[i].Key;
                            mainTexEnv = texEnvs[i].Value;
                            mainTex2D = t2d;
                            // Dedicated primary diffuse/sprite/emissive/foam/trail slots (before noise/flow/detail fallbacks)
                            mainFromPrimaryColorSlot = p < PrimaryColorTextureSlotCount;
                            break;
                        }
                    }
                }
            }

            for (int p = 0; p < AlphaMaskTexturePropertyNames.Length && alphaTex2D == null; p++)
            {
                string key = AlphaMaskTexturePropertyNames[p];
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (string.Equals(texEnvs[i].Key, key, StringComparison.OrdinalIgnoreCase)
                        && texEnvs[i].Value?.m_Texture is { IsNull: false } texPtr)
                    {
                        var resolved = ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver);
                        if (resolved is Texture2D t2d && !Is1DRampTexture(t2d))
                        {
                            alphaSlotName = texEnvs[i].Key;
                            alphaTexEnv = texEnvs[i].Value;
                            alphaTex2D = t2d;
                            break;
                        }
                    }
                }
            }

            for (int p = 0; p < DissolveTexturePropertyNames.Length && dissolveTex2D == null; p++)
            {
                string key = DissolveTexturePropertyNames[p];
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (string.Equals(texEnvs[i].Key, key, StringComparison.OrdinalIgnoreCase)
                        && texEnvs[i].Value?.m_Texture is { IsNull: false } texPtr)
                    {
                        var resolved = ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver);
                        if (resolved is Texture2D t2d && !Is1DRampTexture(t2d))
                        {
                            dissolveSlotName = texEnvs[i].Key;
                            dissolveTexEnv = texEnvs[i].Value;
                            dissolveTex2D = t2d;
                            break;
                        }
                    }
                }
            }

            // Fallback Pass 1: Shader Graph auto-generated Texture2D_* / _SampleTexture2D_* slots
            if (mainTex2D == null && alphaTex2D == null)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    string slotKey = texEnvs[i].Key;
                    if (!IsShaderGraphGeneratedTextureSlot(slotKey) || IsExcludedFallbackTextureSlot(slotKey))
                    {
                        continue;
                    }
                    var env = texEnvs[i].Value;
                    if (env?.m_Texture is { IsNull: false } texPtr)
                    {
                        var resolved = ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver);
                        if (resolved is Texture2D t2d && !Is1DRampTexture(t2d))
                        {
                            mainSlotName = slotKey;
                            mainTexEnv = env;
                            mainTex2D = t2d;
                            mainFromPrimaryColorSlot = true;
                            break;
                        }
                    }
                }
            }

            // Fallback Pass 2: pick first non-auxiliary 2D Texture2D
            if (mainTex2D == null && alphaTex2D == null)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (IsExcludedFallbackTextureSlot(texEnvs[i].Key))
                    {
                        continue;
                    }
                    var env = texEnvs[i].Value;
                    if (env?.m_Texture is { IsNull: false } texPtr)
                    {
                        var resolved = ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver);
                        if (resolved is Texture2D t2d && !Is1DRampTexture(t2d))
                        {
                            mainSlotName = texEnvs[i].Key;
                            mainTexEnv = env;
                            mainTex2D = t2d;
                            break;
                        }
                    }
                }
            }

            // Fallback Pass 3: dissolve-only material (no main or alpha mask, but has dissolve texture)
            if (mainTex2D == null && alphaTex2D == null && dissolveTex2D != null)
            {
                alphaSlotName = dissolveSlotName;
                alphaTexEnv = dissolveTexEnv;
                alphaTex2D = dissolveTex2D;
                dissolveTex2D = null;
            }

            // Fallback Pass 4: last-resort non-hard-excluded 2D texture (e.g. distortion/flow/detail-only shader)
            if (mainTex2D == null && alphaTex2D == null)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (IsHardExcludedTextureSlot(texEnvs[i].Key))
                    {
                        continue;
                    }
                    var env = texEnvs[i].Value;
                    if (env?.m_Texture is { IsNull: false } texPtr)
                    {
                        var resolved = ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver);
                        if (resolved is Texture2D t2d && !Is1DRampTexture(t2d))
                        {
                            mainSlotName = texEnvs[i].Key;
                            mainTexEnv = env;
                            mainTex2D = t2d;
                            break;
                        }
                    }
                }
            }
        }

        // Extract tint color BEFORE distortion-only detection so we know whether base color is near-black
        NumVec4? extractedTint = ExtractMaterialTintColor(material, info.DetectedBlendMode);
        if (extractedTint.HasValue)
        {
            info.MaterialTint = extractedTint.Value;
        }

        bool isDistortionOnly = IsDistortionOnlyMaterial(material, info.ShaderName, mainFromPrimaryColorSlot, extractedTint);
        info.IsDistortionOnly = isDistortionOnly;

        // Distortion-only fallback: if no sprite/opacity texture was found yet, consult distortion/normal slots
        if (isDistortionOnly && mainTex2D == null && alphaTex2D == null && props.m_TexEnvs is { Length: > 0 } distortEnvs)
        {
            for (int p = 0; p < DistortionTexturePropertyNames.Length && alphaTex2D == null; p++)
            {
                string key = DistortionTexturePropertyNames[p];
                for (int i = 0; i < distortEnvs.Length; i++)
                {
                    if (string.Equals(distortEnvs[i].Key, key, StringComparison.OrdinalIgnoreCase)
                        && distortEnvs[i].Value?.m_Texture is { IsNull: false } texPtr)
                    {
                        var resolved = ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver);
                        if (resolved is Texture2D t2d && !Is1DRampTexture(t2d))
                        {
                            alphaSlotName = distortEnvs[i].Key;
                            alphaTexEnv = distortEnvs[i].Value;
                            alphaTex2D = t2d;
                            break;
                        }
                    }
                }
            }
        }

        if (isDistortionOnly)
        {
            info.DistortionEnabled = true;
            // Render distortion-only particles as subtle translucent refraction wisps instead of invisible black or solid boxes
            info.DetectedBlendMode = ParticleBlendMode.AlphaBlend;
            float maxRgb = MathF.Max(info.MaterialTint.X, MathF.Max(info.MaterialTint.Y, info.MaterialTint.Z));
            bool isNearBlackOrDefaultWhite = maxRgb < 0.08f
                || (MathF.Abs(info.MaterialTint.X - 1f) < 0.02f
                    && MathF.Abs(info.MaterialTint.Y - 1f) < 0.02f
                    && MathF.Abs(info.MaterialTint.Z - 1f) < 0.02f);
            info.MaterialTint = isNearBlackOrDefaultWhite
                ? new NumVec4(0.68f, 0.86f, 1.0f, 0.36f)
                : new NumVec4(
                    Math.Clamp(info.MaterialTint.X, 0.25f, 1f),
                    Math.Clamp(info.MaterialTint.Y, 0.25f, 1f),
                    Math.Clamp(info.MaterialTint.Z, 0.25f, 1f),
                    Math.Clamp(info.MaterialTint.W * 0.45f, 0.24f, 0.42f));
        }

        bool forceGrayToAlpha = (TryGetMaterialScalar(material, "_GrayToAlpha", out float grayToAlphaVal) && grayToAlphaVal > 0.5f)
            || isDistortionOnly;

        ExtractSlotTilingOffset(material, mainSlotName, mainTexEnv, out var mainScale, out var mainOffset);
        ExtractSlotTilingOffset(material, alphaSlotName, alphaTexEnv, out var alphaScale, out var alphaOffset);
        ExtractSlotTilingOffset(material, dissolveSlotName, dissolveTexEnv, out var dissolveScale, out var dissolveOffset);

        bool hasDistinctAlphaMask = mainTex2D != null
            && alphaTex2D != null
            && (mainTex2D.m_PathID != alphaTex2D.m_PathID || !ReferenceEquals(mainTex2D.assetsFile, alphaTex2D.assetsFile));

        bool hasDistinctDissolveMask = !hasDistinctAlphaMask
            && mainTex2D != null
            && dissolveTex2D != null
            && (mainTex2D.m_PathID != dissolveTex2D.m_PathID || !ReferenceEquals(mainTex2D.assetsFile, dissolveTex2D.assetsFile));

        if (hasDistinctAlphaMask && mainTex2D != null && alphaTex2D != null)
        {
            string mainId = $"{mainTex2D.assetsFile?.fileName ?? string.Empty}:{mainTex2D.m_PathID}";
            string alphaId = $"{alphaTex2D.assetsFile?.fileName ?? string.Empty}:{alphaTex2D.m_PathID}";
            string composedKey = $"comp:{mainId}|{alphaId}|{mainScale.X:0.##}x{mainScale.Y:0.##}|{alphaScale.X:0.##}x{alphaScale.Y:0.##}";

            bool useAlphaTiling = false;
            if (!textures.ContainsKey(composedKey))
            {
                try
                {
                    using var rawMain = mainTex2D.ConvertToImage(flip: true);
                    using var rawAlpha = alphaTex2D.ConvertToImage(flip: true);
                    if (rawMain != null && rawAlpha != null)
                    {
                        var mainStats = AnalyzeParticleBitmap(rawMain);
                        var alphaStats = AnalyzeParticleBitmap(rawAlpha);

                        if (mainStats.MinAlpha < 220 && mainStats.EdgeOpaqueRatio < 0.55f)
                        {
                            // Main texture already carries an artist-authored transparent silhouette
                            textures[composedKey] = NormalizeParticleTexture(rawMain, forceGrayToAlpha: false);
                        }
                        else if (alphaStats.MinAlpha < 220 || alphaStats.EdgeAvgLuma < 0.35f)
                        {
                            // Compose tiling main detail inside silhouette alpha mask (common in Shader Graph VFX)
                            textures[composedKey] = ComposeParticleTextureWithAlphaMask(rawMain, rawAlpha, mainScale, alphaScale);
                            useAlphaTiling = true;
                        }
                        else
                        {
                            textures[composedKey] = NormalizeParticleTexture(rawMain, forceGrayToAlpha);
                        }
                    }
                    else if (rawAlpha != null)
                    {
                        textures[composedKey] = NormalizeParticleTexture(rawAlpha, forceGrayToAlpha: true);
                        useAlphaTiling = true;
                    }
                    else if (rawMain != null)
                    {
                        textures[composedKey] = NormalizeParticleTexture(rawMain, forceGrayToAlpha);
                    }
                }
                catch
                {
                    // Skip unreadable texture and allow renderer soft-glow fallback
                }
            }
            else
            {
                // Cached composed sprite uses alpha tiling when main texture was opaque noise
                useAlphaTiling = alphaScale.X > 1.01f || alphaScale.Y > 1.01f || mainScale.X > 1.01f || mainScale.Y > 1.01f;
            }

            if (textures.ContainsKey(composedKey))
            {
                info.TextureKey = composedKey;
                info.TextureScale = useAlphaTiling ? alphaScale : mainScale;
                info.TextureOffset = useAlphaTiling ? alphaOffset : mainOffset;
            }
        }
        else if (hasDistinctDissolveMask && mainTex2D != null && dissolveTex2D != null)
        {
            string mainId = $"{mainTex2D.assetsFile?.fileName ?? string.Empty}:{mainTex2D.m_PathID}";
            string disId = $"{dissolveTex2D.assetsFile?.fileName ?? string.Empty}:{dissolveTex2D.m_PathID}";
            bool preferLumaForAdditive = info.DetectedBlendMode == ParticleBlendMode.Additive;
            string disKey = $"dis:{mainId}|{disId}|{(forceGrayToAlpha ? "g" : "s")}|{(preferLumaForAdditive ? "a" : "n")}";

            if (!textures.ContainsKey(disKey))
            {
                try
                {
                    using var rawMain = mainTex2D.ConvertToImage(flip: true);
                    using var rawDissolve = dissolveTex2D.ConvertToImage(flip: true);
                    if (rawMain != null && rawDissolve != null)
                    {
                        var mainStats = AnalyzeParticleBitmap(rawMain);
                        var disStats = AnalyzeParticleBitmap(rawDissolve);
                        bool mainHasOwnSilhouette = (mainStats.MinAlpha < 220 && mainStats.EdgeOpaqueRatio < 0.55f)
                            || mainStats.EdgeAvgLuma < 0.30f;

                        if (!mainHasOwnSilhouette && (disStats.MinAlpha < 220 || disStats.EdgeAvgLuma < 0.35f))
                        {
                            textures[disKey] = ComposeParticleTextureWithAlphaMask(rawMain, rawDissolve, mainScale, dissolveScale);
                        }
                        else
                        {
                            textures[disKey] = NormalizeParticleTexture(rawMain, forceGrayToAlpha, preferLumaForAdditive);
                        }
                    }
                    else if (rawMain != null)
                    {
                        textures[disKey] = NormalizeParticleTexture(rawMain, forceGrayToAlpha, preferLumaForAdditive);
                    }
                    else if (rawDissolve != null)
                    {
                        textures[disKey] = NormalizeParticleTexture(rawDissolve, forceGrayToAlpha: true, preferLumaForAdditive);
                    }
                }
                catch
                {
                    // Skip unreadable texture
                }
            }

            if (textures.ContainsKey(disKey))
            {
                info.TextureKey = disKey;
                info.TextureScale = mainScale;
                info.TextureOffset = mainOffset;
            }
        }
        else
        {
            Texture2D? chosenTex2D = mainTex2D ?? alphaTex2D;
            bool isFromAlphaSlot = mainTex2D == null && alphaTex2D != null;
            info.TextureScale = isFromAlphaSlot ? alphaScale : mainScale;
            info.TextureOffset = isFromAlphaSlot ? alphaOffset : mainOffset;

            if (chosenTex2D != null)
            {
                bool sameTexInAlphaSlot = mainTex2D != null
                    && alphaTex2D != null
                    && mainTex2D.m_PathID == alphaTex2D.m_PathID
                    && ReferenceEquals(mainTex2D.assetsFile, alphaTex2D.assetsFile);
                bool treatAsGrayMask = forceGrayToAlpha
                    || isFromAlphaSlot
                    || sameTexInAlphaSlot
                    || IsSingleChannelRedFormat(chosenTex2D.m_TextureFormat);
                bool preferLumaForAdditive = info.DetectedBlendMode == ParticleBlendMode.Additive;
                string modeTag = treatAsGrayMask ? "g2a" : (preferLumaForAdditive ? "add" : "std");
                string texKey = $"{chosenTex2D.assetsFile?.fileName ?? string.Empty}:{chosenTex2D.m_PathID}:{modeTag}";
                if (!textures.ContainsKey(texKey))
                {
                    try
                    {
                        using var rawBmp = chosenTex2D.ConvertToImage(flip: true);
                        if (rawBmp != null)
                        {
                            textures[texKey] = NormalizeParticleTexture(rawBmp, treatAsGrayMask, preferLumaForAdditive);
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
        }

        // Last-resort Fallback Pass 5: when no 2D texture existed at all in m_TexEnvs,
        // accept a non-auxiliary thin/1D ramp texture if the material explicitly binds one.
        if (info.TextureKey == null && props.m_TexEnvs is { Length: > 0 } rampFallbackEnvs)
        {
            for (int i = 0; i < rampFallbackEnvs.Length; i++)
            {
                string slotKey = rampFallbackEnvs[i].Key;
                if (IsHardExcludedTextureSlot(slotKey)
                    && !slotKey.Contains("Gradient", StringComparison.OrdinalIgnoreCase)
                    && !slotKey.Contains("Ramp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var env = rampFallbackEnvs[i].Value;
                if (env?.m_Texture is { IsNull: false } texPtr
                    && ResolvePPtr(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, resolver) is Texture2D rampTex
                    && rampTex.m_Width > 0 && rampTex.m_Height > 0)
                {
                    string rampKey = $"{rampTex.assetsFile?.fileName ?? string.Empty}:{rampTex.m_PathID}:ramp";
                    if (!textures.ContainsKey(rampKey))
                    {
                        try
                        {
                            using var rawBmp = rampTex.ConvertToImage(flip: true);
                            if (rawBmp != null)
                            {
                                textures[rampKey] = NormalizeParticleTexture(rawBmp, false, info.DetectedBlendMode == ParticleBlendMode.Additive);
                            }
                        }
                        catch
                        {
                            // Ignore unreadable ramp texture
                        }
                    }
                    if (textures.ContainsKey(rampKey))
                    {
                        info.TextureKey = rampKey;
                        ExtractSlotTilingOffset(material, slotKey, env, out var rScale, out var rOffset);
                        info.TextureScale = rScale;
                        info.TextureOffset = rOffset;
                        break;
                    }
                }
            }
        }

        // Unity built-in default sprite/line/particle materials (e.g. Sprites-Default, Default-Line,
        // Default-Particle, Default-ParticleSystem) serialize _MainTex=null and rely on Unity's internal
        // default sprite/ribbon textures at runtime. Bind a matching procedural built-in texture.
        if (info.TextureKey == null && IsUnityBuiltInDefaultMaterial(info.MaterialName, info.ShaderName))
        {
            bool useRibbon = isTrailMaterial
                || info.MaterialName.Contains("Line", StringComparison.OrdinalIgnoreCase)
                || info.MaterialName.Contains("Trail", StringComparison.OrdinalIgnoreCase);
            string builtinKey = useRibbon ? "builtin:default_ribbon" : "builtin:default_particle";
            if (!textures.ContainsKey(builtinKey))
            {
                textures[builtinKey] = useRibbon
                    ? CreateBuiltInSoftRibbonBitmap(64, 64)
                    : CreateBuiltInSoftParticleBitmap(64);
            }
            info.TextureKey = builtinKey;
        }

        return info;
    }

    private static NumVec4? ExtractMaterialTintColor(Material material, ParticleBlendMode blendMode)
    {
        var colors = material.m_SavedProperties?.m_Colors;
        if (colors == null || colors.Length == 0)
        {
            return null;
        }

        bool emissionExplicitlyDisabled = TryGetMaterialScalar(material, "_EmissionEnabled", out float emEn) && emEn <= 0.5f;

        NumVec4? chosenTint = null;
        bool chosenIsDefaultWhite = false;

        for (int p = 0; p < PriorityTintPropertyNames.Length; p++)
        {
            string key = PriorityTintPropertyNames[p];
            for (int i = 0; i < colors.Length; i++)
            {
                if (!string.Equals(colors[i].Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var c = colors[i].Value;
                // Skip unused all-zero slots (common on Shader Graph materials with inactive sub-layers)
                if (c.R <= 1e-4f && c.G <= 1e-4f && c.B <= 1e-4f && c.A <= 1e-4f)
                {
                    continue;
                }

                // Unity legacy particle shaders multiply _TintColor by 2.0
                float boost = string.Equals(key, "_TintColor", StringComparison.OrdinalIgnoreCase) ? 2f : 1f;
                float r = MathF.Max(0f, SanitizeFinite(c.R * boost, 1f));
                float g = MathF.Max(0f, SanitizeFinite(c.G * boost, 1f));
                float b = MathF.Max(0f, SanitizeFinite(c.B * boost, 1f));
                float a = Math.Clamp(SanitizeFinite(c.A * boost, 1f), 0f, 1f);

                if (string.Equals(key, "_EmissiveColor", StringComparison.OrdinalIgnoreCase))
                {
                    if (emissionExplicitlyDisabled || (r <= 1e-4f && g <= 1e-4f && b <= 1e-4f))
                    {
                        continue;
                    }
                    if (a <= 0.001f)
                    {
                        a = 1f;
                    }
                }

                // Many URP / Shader Graph VFX materials store RGB-only color properties (e.g. _MainColor = (1,1,1,0))
                // while deriving opacity from texture/vertex alpha. Never let A=0 turn an active particle invisible.
                bool rgbOnlyZeroAlpha = a <= 0.01f && (r > 0.01f || g > 0.01f || b > 0.01f);
                if (rgbOnlyZeroAlpha)
                {
                    bool rgbIsWhite = MathF.Abs(r - 1f) < 0.02f && MathF.Abs(g - 1f) < 0.02f && MathF.Abs(b - 1f) < 0.02f;
                    if (chosenTint != null && rgbIsWhite)
                    {
                        continue;
                    }
                    a = 1f;
                }

                var mapped = MapHdrMaterialTint(new NumVec4(r, g, b, a), blendMode);
                bool isPlainWhite = MathF.Abs(r - 1f) < 0.01f
                    && MathF.Abs(g - 1f) < 0.01f
                    && MathF.Abs(b - 1f) < 0.01f
                    && MathF.Abs(a - 1f) < 0.01f;

                if (chosenTint == null)
                {
                    chosenTint = mapped;
                    chosenIsDefaultWhite = isPlainWhite;
                    if (!isPlainWhite)
                    {
                        break;
                    }
                }
                else if (chosenIsDefaultWhite && !isPlainWhite)
                {
                    chosenTint = mapped;
                    chosenIsDefaultWhite = false;
                    break;
                }
            }

            if (chosenTint != null && !chosenIsDefaultWhite)
            {
                break;
            }
        }

        // Consult secondary accent/glow/edge/trail/Shader Graph color slots when no primary tint existed
        // (or when primary tint was solid black on an additive glow material).
        bool primaryWasBlackOnAdditive = chosenTint.HasValue
            && blendMode == ParticleBlendMode.Additive
            && chosenTint.Value.X <= 0.01f && chosenTint.Value.Y <= 0.01f && chosenTint.Value.Z <= 0.01f;

        if (chosenTint == null || primaryWasBlackOnAdditive)
        {
            for (int p = 0; p < SecondaryFallbackTintPropertyNames.Length; p++)
            {
                string key = SecondaryFallbackTintPropertyNames[p];
                if (emissionExplicitlyDisabled && string.Equals(key, "_EmissionColor", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                bool foundSecondary = false;
                for (int i = 0; i < colors.Length; i++)
                {
                    if (!string.Equals(colors[i].Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var c = colors[i].Value;
                    if (c.R <= 1e-4f && c.G <= 1e-4f && c.B <= 1e-4f && (c.A <= 1e-4f || primaryWasBlackOnAdditive))
                    {
                        continue;
                    }
                    float r = MathF.Max(0f, SanitizeFinite(c.R, 1f));
                    float g = MathF.Max(0f, SanitizeFinite(c.G, 1f));
                    float b = MathF.Max(0f, SanitizeFinite(c.B, 1f));
                    float a = Math.Clamp(SanitizeFinite(c.A, 1f), 0f, 1f);
                    if (a <= 0.01f && (r > 0.01f || g > 0.01f || b > 0.01f))
                    {
                        a = 1f;
                    }
                    chosenTint = MapHdrMaterialTint(new NumVec4(r, g, b, a), blendMode);
                    foundSecondary = true;
                    break;
                }
                if (foundSecondary)
                {
                    break;
                }
            }
        }

        // Shader Graph auto-generated Color_* / _Color_* fallback when no named tint property matched
        if (chosenTint == null)
        {
            for (int i = 0; i < colors.Length; i++)
            {
                string key = colors[i].Key;
                if (!IsShaderGraphGeneratedColorSlot(key))
                {
                    continue;
                }
                var c = colors[i].Value;
                if (c.R <= 1e-4f && c.G <= 1e-4f && c.B <= 1e-4f && c.A <= 1e-4f)
                {
                    continue;
                }
                float r = MathF.Max(0f, SanitizeFinite(c.R, 1f));
                float g = MathF.Max(0f, SanitizeFinite(c.G, 1f));
                float b = MathF.Max(0f, SanitizeFinite(c.B, 1f));
                float a = Math.Clamp(SanitizeFinite(c.A, 1f), 0f, 1f);
                if (a <= 0.01f && (r > 0.01f || g > 0.01f || b > 0.01f))
                {
                    a = 1f;
                }
                chosenTint = MapHdrMaterialTint(new NumVec4(r, g, b, a), blendMode);
                break;
            }
        }

        return chosenTint;
    }

    private static bool IsDistortionOnlyMaterial(
        Material material,
        string shaderName,
        bool hasPrimaryColorTexture,
        NumVec4? extractedTint)
    {
        if (TryGetMaterialScalar(material, "_DistortionOnly", out float distortOnly) && distortOnly > 0.5f)
        {
            return true;
        }

        bool tintIsNearBlack = extractedTint.HasValue
            && extractedTint.Value.X <= 0.05f
            && extractedTint.Value.Y <= 0.05f
            && extractedTint.Value.Z <= 0.05f;

        // URP / Built-in Particles Lit & Unlit distortion-only setup (e.g. Ripple: _DistortionEnabled=1, _DistortionBlend=1, _BaseColor=black)
        if (TryGetMaterialScalar(material, "_DistortionEnabled", out float distortEnabled) && distortEnabled > 0.5f)
        {
            float distortBlend = TryGetMaterialScalar(material, "_DistortionBlend", out float db) ? db : 0.5f;
            if (distortBlend >= 0.75f && (tintIsNearBlack || !extractedTint.HasValue))
            {
                return true;
            }
        }

        string matName = material.m_Name ?? string.Empty;
        if (HasStrongHdrEmissiveGlow(material, matName))
        {
            return false;
        }

        if (ContainsAnyToken(shaderName, "Refraction", "HeatHaze", "HeatDistort", "ScreenDistort", "GrabDistort", "DistortionOnly", "DistortOnly"))
        {
            return true;
        }

        // Generic "Distort" shader name: only treat as distortion-only when no diffuse color texture & no saturated color tint exist
        if (ContainsAnyToken(shaderName, "Distort"))
        {
            bool tintIsPlainWhiteOrAbsent = !extractedTint.HasValue
                || tintIsNearBlack
                || (MathF.Abs(extractedTint.Value.X - 1f) < 0.02f
                    && MathF.Abs(extractedTint.Value.Y - 1f) < 0.02f
                    && MathF.Abs(extractedTint.Value.Z - 1f) < 0.02f);
            if (!hasPrimaryColorTexture && tintIsPlainWhiteOrAbsent)
            {
                return true;
            }
        }

        return false;
    }

    private static bool Is1DRampTexture(Texture2D t2d)
    {
        return t2d.m_Width <= 4 || t2d.m_Height <= 4;
    }

    private static bool IsSingleChannelRedFormat(TextureFormat format)
    {
        return format is TextureFormat.R8
            or TextureFormat.R16
            or TextureFormat.RHalf
            or TextureFormat.RFloat
            or TextureFormat.BC4
            or TextureFormat.EAC_R
            or TextureFormat.EAC_R_SIGNED;
    }

    private static bool IsShaderGraphGeneratedTextureSlot(string? slotName)
    {
        if (string.IsNullOrWhiteSpace(slotName))
        {
            return false;
        }
        return slotName.StartsWith("Texture2D_", StringComparison.OrdinalIgnoreCase)
            || slotName.StartsWith("_Texture2D_", StringComparison.OrdinalIgnoreCase)
            || slotName.Contains("SampleTexture2D", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsShaderGraphGeneratedColorSlot(string? slotName)
    {
        if (string.IsNullOrWhiteSpace(slotName))
        {
            return false;
        }
        if (!(slotName.StartsWith("Color_", StringComparison.OrdinalIgnoreCase)
              || slotName.StartsWith("_Color_", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        for (int i = 0; i < ExcludedColorVectorTokens.Length; i++)
        {
            if (slotName.Contains(ExcludedColorVectorTokens[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsHardExcludedTextureSlot(string? slotName)
    {
        if (string.IsNullOrWhiteSpace(slotName))
        {
            return true;
        }
        for (int i = 0; i < HardExcludedTextureTokens.Length; i++)
        {
            if (slotName.Contains(HardExcludedTextureTokens[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private readonly record struct ParticleBitmapStats(
        byte MinAlpha,
        byte MaxAlpha,
        float EdgeAvgLuma,
        float EdgeOpaqueRatio,
        bool IsRedOnlyMask);

    private static bool IsExcludedFallbackTextureSlot(string? slotName)
    {
        if (string.IsNullOrWhiteSpace(slotName))
        {
            return true;
        }

        for (int i = 0; i < ExcludedFallbackTextureTokens.Length; i++)
        {
            if (slotName.Contains(ExcludedFallbackTextureTokens[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void ExtractSlotTilingOffset(
        Material material,
        string? slotName,
        UnityTexEnv? texEnv,
        out NumVec2 scale,
        out NumVec2 offset)
    {
        scale = NumVec2.One;
        offset = NumVec2.Zero;

        if (texEnv != null)
        {
            float sx = float.IsFinite(texEnv.m_Scale.X) && MathF.Abs(texEnv.m_Scale.X) > 1e-5f ? texEnv.m_Scale.X : 1f;
            float sy = float.IsFinite(texEnv.m_Scale.Y) && MathF.Abs(texEnv.m_Scale.Y) > 1e-5f ? texEnv.m_Scale.Y : 1f;
            float ox = float.IsFinite(texEnv.m_Offset.X) ? texEnv.m_Offset.X : 0f;
            float oy = float.IsFinite(texEnv.m_Offset.Y) ? texEnv.m_Offset.Y : 0f;
            scale = new NumVec2(sx, sy);
            offset = new NumVec2(ox, oy);
        }

        // Shader Graph / Amplify VFX materials often store per-slot tiling & offset as Vector4 in m_Colors
        if (!string.IsNullOrWhiteSpace(slotName)
            && MathF.Abs(scale.X - 1f) < 1e-3f
            && MathF.Abs(scale.Y - 1f) < 1e-3f
            && material.m_SavedProperties?.m_Colors is { Length: > 0 } colors)
        {
            string c1 = slotName + "_Tiling_Offset";
            string c2 = slotName + "_TilingOffset";
            string c3 = slotName + "_ST";
            string c4 = slotName + "TilingOffset";
            for (int i = 0; i < colors.Length; i++)
            {
                string k = colors[i].Key;
                if (string.Equals(k, c1, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, c2, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, c3, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, c4, StringComparison.OrdinalIgnoreCase))
                {
                    var v = colors[i].Value;
                    if (float.IsFinite(v.R) && float.IsFinite(v.G) && MathF.Abs(v.R) > 1e-4f && MathF.Abs(v.G) > 1e-4f)
                    {
                        scale = new NumVec2(v.R, v.G);
                        offset = new NumVec2(
                            float.IsFinite(v.B) ? v.B : 0f,
                            float.IsFinite(v.A) ? v.A : 0f);
                    }
                    break;
                }
            }
        }
    }

    private static NumVec4 MapHdrMaterialTint(NumVec4 raw, ParticleBlendMode blendMode)
    {
        float maxRgb = MathF.Max(raw.X, MathF.Max(raw.Y, raw.Z));
        if (maxRgb <= 1.001f)
        {
            return new NumVec4(
                Math.Clamp(raw.X, 0f, 1f),
                Math.Clamp(raw.Y, 0f, 1f),
                Math.Clamp(raw.Z, 0f, 1f),
                Math.Clamp(raw.W, 0f, 1f));
        }

        // Non-additive alpha/smoke particles should not be blown out by huge HDRP luminance scalars
        if (blendMode == ParticleBlendMode.AlphaBlend || blendMode == ParticleBlendMode.Multiply)
        {
            float inv = 1f / maxRgb;
            return new NumVec4(
                Math.Clamp(raw.X * inv, 0f, 1f),
                Math.Clamp(raw.Y * inv, 0f, 1f),
                Math.Clamp(raw.Z * inv, 0f, 1f),
                Math.Clamp(raw.W, 0f, 1f));
        }

        // Perceptually compress huge HDR linear multipliers (e.g. 12..1024) into a nuanced 1.0..1.85 glow boost
        // so overlapping additive fire/spark sprites retain internal noise detail instead of flat-clipping.
        float mappedPeak = 1f + MathF.Min(0.85f, MathF.Log2(1f + (maxRgb - 1f)) * 0.10f);
        float scale = mappedPeak / maxRgb;
        return new NumVec4(
            raw.X * scale,
            raw.Y * scale,
            raw.Z * scale,
            Math.Clamp(raw.W, 0f, 1f));
    }

    private static ParticleBitmapStats AnalyzeParticleBitmap(SKBitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        if (w <= 0 || h <= 0)
        {
            return new ParticleBitmapStats(255, 255, 0f, 1f, false);
        }

        byte minA = 255;
        byte maxA = 0;
        byte maxR = 0;
        byte maxG = 0;
        byte maxB = 0;
        int stepX = Math.Max(1, w / 48);
        int stepY = Math.Max(1, h / 48);

        for (int y = 0; y < h; y += stepY)
        {
            for (int x = 0; x < w; x += stepX)
            {
                var px = bmp.GetPixel(x, y);
                byte a = px.Alpha;
                if (a < minA) minA = a;
                if (a > maxA) maxA = a;
                if (px.Red > maxR) maxR = px.Red;
                if (px.Green > maxG) maxG = px.Green;
                if (px.Blue > maxB) maxB = px.Blue;
            }
        }

        double edgeLumaSum = 0;
        int edgeOpaque = 0;
        int edgeCount = 0;
        int exStep = Math.Max(1, w / 32);
        int eyStep = Math.Max(1, h / 32);

        void SampleEdge(int x, int y)
        {
            var px = bmp.GetPixel(x, y);
            edgeLumaSum += Math.Max(px.Red, Math.Max(px.Green, px.Blue)) / 255.0;
            if (px.Alpha > 24) edgeOpaque++;
            edgeCount++;
        }

        for (int x = 0; x < w; x += exStep)
        {
            SampleEdge(x, 0);
            SampleEdge(x, h - 1);
        }
        for (int y = 0; y < h; y += eyStep)
        {
            SampleEdge(0, y);
            SampleEdge(w - 1, y);
        }

        float avgLuma = edgeCount > 0 ? (float)(edgeLumaSum / edgeCount) : 0f;
        float opaqueRatio = edgeCount > 0 ? (float)edgeOpaque / edgeCount : 1f;
        // Single-channel Unity masks (R8 / R16 / RHalf / RFloat / BC4 / EAC_R) decode into BGRA8888 as (B=0, G=0, R=mask, A=255)
        bool isRedOnlyMask = maxR > 8 && maxG <= 2 && maxB <= 2 && minA >= 240;
        return new ParticleBitmapStats(minA, maxA, avgLuma, opaqueRatio, isRedOnlyMask);
    }

    private const int MaxParticlePreviewTextureDim = 1024;

    private static SKBitmap DownscaleIfOversized(SKBitmap source, int maxDim = MaxParticlePreviewTextureDim)
    {
        if (source.Width <= maxDim && source.Height <= maxDim)
        {
            return source;
        }

        float scale = MathF.Min(maxDim / (float)source.Width, maxDim / (float)source.Height);
        int newW = Math.Max(1, (int)MathF.Round(source.Width * scale));
        int newH = Math.Max(1, (int)MathF.Round(source.Height * scale));
        var resized = new SKBitmap(new SKImageInfo(newW, newH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(resized))
        {
            canvas.Clear(SKColors.Transparent);
            using var img = SKImage.FromBitmap(source);
            canvas.DrawImage(
                img,
                new SKRect(0, 0, source.Width, source.Height),
                new SKRect(0, 0, newW, newH),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        source.Dispose();
        return resized;
    }

    /// <summary>
    /// Normalizes a decoded particle texture into <see cref="SKColorType.Bgra8888"/> / <see cref="SKAlphaType.Premul"/>,
    /// synthesizing smooth luminance alpha for opaque-alpha black-background RGB/DXT1 particle sheets
    /// and feathering opaque seamless noise textures so particle quads never render as opaque dark boxes.
    /// </summary>
    public static SKBitmap NormalizeParticleTexture(
        SKBitmap source,
        bool forceGrayToAlpha = false,
        bool preferLumaForAdditive = false)
    {
        ArgumentNullException.ThrowIfNull(source);

        SKBitmap? scaledSource = null;
        if (source.Width > MaxParticlePreviewTextureDim || source.Height > MaxParticlePreviewTextureDim)
        {
            float scale = MathF.Min(MaxParticlePreviewTextureDim / (float)source.Width, MaxParticlePreviewTextureDim / (float)source.Height);
            int newW = Math.Max(1, (int)MathF.Round(source.Width * scale));
            int newH = Math.Max(1, (int)MathF.Round(source.Height * scale));
            scaledSource = new SKBitmap(new SKImageInfo(newW, newH, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            using var scCanvas = new SKCanvas(scaledSource);
            scCanvas.Clear(SKColors.Transparent);
            using var scImg = SKImage.FromBitmap(source);
            scCanvas.DrawImage(
                scImg,
                new SKRect(0, 0, source.Width, source.Height),
                new SKRect(0, 0, newW, newH),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            source = scaledSource;
        }

        try
        {
        int w = source.Width;
        int h = source.Height;
        var outInfo = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        var result = new SKBitmap(outInfo);
        if (w <= 0 || h <= 0)
        {
            return result;
        }

        var stats = AnalyzeParticleBitmap(source);

        // Ensure source is read as unpremultiplied Bgra8888 so channel math is exact
        using var unpremul = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (!source.CopyTo(unpremul, SKColorType.Bgra8888))
        {
            using var c = new SKCanvas(unpremul);
            c.Clear(SKColors.Transparent);
            c.DrawBitmap(source, 0, 0);
        }

        var srcSpan = unpremul.GetPixelSpan();
        var dstSpan = result.GetPixelSpan();
        int srcRowBytes = unpremul.RowBytes;
        int dstRowBytes = result.RowBytes;

        bool hasArtistAlpha = stats.MinAlpha < 220 && stats.EdgeOpaqueRatio < 0.60f;
        // DXT5/BC7 textures whose unused alpha channel has compression noise (e.g. A=[208..255]) still have
        // fully opaque borders (EdgeOpaqueRatio >= 0.85, MinAlpha >= 128) and rely on luminance for transparency.
        bool hasOpaqueBorder = stats.MinAlpha >= 240 || (stats.EdgeOpaqueRatio >= 0.85f && stats.MinAlpha >= 128);
        bool isRedOnlyMask = stats.IsRedOnlyMask;
        bool synthesizeLumaAlpha = !hasArtistAlpha && (
            forceGrayToAlpha
            || (hasOpaqueBorder && stats.EdgeAvgLuma < 0.35f)
            || (preferLumaForAdditive && stats.EdgeOpaqueRatio >= 0.70f && stats.EdgeAvgLuma < 0.38f));
        bool applyRadialFeather = !hasArtistAlpha && !synthesizeLumaAlpha && hasOpaqueBorder && stats.EdgeAvgLuma >= 0.35f;

        if (synthesizeLumaAlpha)
        {
            for (int y = 0; y < h; y++)
            {
                int sRow = y * srcRowBytes;
                int dRow = y * dstRowBytes;
                for (int x = 0; x < w; x++)
                {
                    int si = sRow + x * 4;
                    int di = dRow + x * 4;
                    byte b = srcSpan[si];
                    byte g = srcSpan[si + 1];
                    byte r = srcSpan[si + 2];

                    int maxC = isRedOnlyMask ? r : (r > g ? (r > b ? r : b) : (g > b ? g : b));
                    int minC = isRedOnlyMask ? r : (r < g ? (r < b ? r : b) : (g < b ? g : b));

                    // Clean DXT1 near-black compression artifacts (<= 4) cleanly to transparent
                    int outA = maxC <= 4 ? 0 : Math.Min(255, ((maxC - 4) * 255 + 125) / 251);
                    if (outA == 0)
                    {
                        dstSpan[di] = 0;
                        dstSpan[di + 1] = 0;
                        dstSpan[di + 2] = 0;
                        dstSpan[di + 3] = 0;
                    }
                    else if (isRedOnlyMask || maxC - minC <= 14)
                    {
                        // Grayscale or single-channel R-only (R8/RHalf/BC4) mask -> premultiplied white
                        // so any emitter/material tint (white foam, blue water, dark smoke) renders accurately
                        byte aByte = (byte)outA;
                        dstSpan[di] = aByte;
                        dstSpan[di + 1] = aByte;
                        dstSpan[di + 2] = aByte;
                        dstSpan[di + 3] = aByte;
                    }
                    else
                    {
                        // Colored particle on black -> preserve saturated hue without dark halo
                        dstSpan[di] = (byte)((b * outA + (maxC >> 1)) / maxC);
                        dstSpan[di + 1] = (byte)((g * outA + (maxC >> 1)) / maxC);
                        dstSpan[di + 2] = (byte)((r * outA + (maxC >> 1)) / maxC);
                        dstSpan[di + 3] = (byte)outA;
                    }
                }
            }
        }
        else if (applyRadialFeather)
        {
            float invHalfW = 2f / MathF.Max(1f, w);
            float invHalfH = 2f / MathF.Max(1f, h);
            for (int y = 0; y < h; y++)
            {
                float ny = (y + 0.5f) * invHalfH - 1f;
                int sRow = y * srcRowBytes;
                int dRow = y * dstRowBytes;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x + 0.5f) * invHalfW - 1f;
                    float dist = MathF.Sqrt(nx * nx + ny * ny);
                    float edge = Math.Clamp((0.98f - dist) / 0.50f, 0f, 1f);
                    float mask = edge * edge * (3f - 2f * edge);

                    int si = sRow + x * 4;
                    int di = dRow + x * 4;
                    if (isRedOnlyMask)
                    {
                        // Seamless single-channel R-only noise/foam texture: use R as grayscale luminance with radial feather
                        int lum = srcSpan[si + 2];
                        int outA = (int)MathF.Round(mask * lum);
                        byte aByte = (byte)Math.Clamp(outA, 0, 255);
                        dstSpan[di] = aByte;
                        dstSpan[di + 1] = aByte;
                        dstSpan[di + 2] = aByte;
                        dstSpan[di + 3] = aByte;
                    }
                    else
                    {
                        int outA = (int)MathF.Round(mask * 255f);
                        dstSpan[di] = (byte)((srcSpan[si] * outA + 127) / 255);
                        dstSpan[di + 1] = (byte)((srcSpan[si + 1] * outA + 127) / 255);
                        dstSpan[di + 2] = (byte)((srcSpan[si + 2] * outA + 127) / 255);
                        dstSpan[di + 3] = (byte)outA;
                    }
                }
            }
        }
        else
        {
            // Preserve existing artist-authored alpha channel in Premul Bgra8888
            for (int y = 0; y < h; y++)
            {
                int sRow = y * srcRowBytes;
                int dRow = y * dstRowBytes;
                for (int x = 0; x < w; x++)
                {
                    int si = sRow + x * 4;
                    int di = dRow + x * 4;
                    byte a = srcSpan[si + 3];
                    if (a == 0)
                    {
                        dstSpan[di] = 0;
                        dstSpan[di + 1] = 0;
                        dstSpan[di + 2] = 0;
                        dstSpan[di + 3] = 0;
                    }
                    else if (a == 255)
                    {
                        dstSpan[di] = srcSpan[si];
                        dstSpan[di + 1] = srcSpan[si + 1];
                        dstSpan[di + 2] = srcSpan[si + 2];
                        dstSpan[di + 3] = 255;
                    }
                    else
                    {
                        dstSpan[di] = (byte)((srcSpan[si] * a + 127) / 255);
                        dstSpan[di + 1] = (byte)((srcSpan[si + 1] * a + 127) / 255);
                        dstSpan[di + 2] = (byte)((srcSpan[si + 2] * a + 127) / 255);
                        dstSpan[di + 3] = a;
                    }
                }
            }
        }

        return result;
        }
        finally
        {
            scaledSource?.Dispose();
        }
    }

    /// <summary>
    /// Composes a tiling RGB detail texture (<c>_Main</c>) with a silhouette alpha mask texture (<c>_Alpha</c> / <c>_Mask</c>)
    /// </summary>
    public static SKBitmap ComposeParticleTextureWithAlphaMask(
        SKBitmap mainBitmap,
        SKBitmap alphaBitmap,
        NumVec2 mainTiling,
        NumVec2 alphaTiling)
    {
        ArgumentNullException.ThrowIfNull(mainBitmap);
        ArgumentNullException.ThrowIfNull(alphaBitmap);

        int w = alphaBitmap.Width;
        int h = alphaBitmap.Height;
        var outInfo = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        var result = new SKBitmap(outInfo);
        if (w <= 0 || h <= 0 || mainBitmap.Width <= 0 || mainBitmap.Height <= 0)
        {
            return result;
        }

        var mainStats = AnalyzeParticleBitmap(mainBitmap);
        var alphaStats = AnalyzeParticleBitmap(alphaBitmap);
        bool useAlphaChannel = alphaStats.MinAlpha < 220 && alphaStats.EdgeOpaqueRatio < 0.60f;
        bool mainIsDarkBgSprite = mainStats.EdgeAvgLuma < 0.25f;

        using var alphaUnpremul = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (!alphaBitmap.CopyTo(alphaUnpremul, SKColorType.Bgra8888))
        {
            using var c = new SKCanvas(alphaUnpremul);
            c.Clear(SKColors.Transparent);
            c.DrawBitmap(alphaBitmap, 0, 0);
        }

        int mw = mainBitmap.Width;
        int mh = mainBitmap.Height;
        using var mainUnpremul = new SKBitmap(new SKImageInfo(mw, mh, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (!mainBitmap.CopyTo(mainUnpremul, SKColorType.Bgra8888))
        {
            using var c = new SKCanvas(mainUnpremul);
            c.Clear(SKColors.Transparent);
            c.DrawBitmap(mainBitmap, 0, 0);
        }

        var aSpan = alphaUnpremul.GetPixelSpan();
        var mSpan = mainUnpremul.GetPixelSpan();
        var dSpan = result.GetPixelSpan();
        int aRowBytes = alphaUnpremul.RowBytes;
        int mRowBytes = mainUnpremul.RowBytes;
        int dRowBytes = result.RowBytes;

        float alphaScaleX = MathF.Abs(alphaTiling.X);
        float alphaScaleY = MathF.Abs(alphaTiling.Y);
        float relScaleX = alphaScaleX > 1e-6f ? MathF.Max(1e-4f, MathF.Abs(mainTiling.X) / alphaScaleX) : MathF.Max(1e-4f, MathF.Abs(mainTiling.X));
        float relScaleY = alphaScaleY > 1e-6f ? MathF.Max(1e-4f, MathF.Abs(mainTiling.Y) / alphaScaleY) : MathF.Max(1e-4f, MathF.Abs(mainTiling.Y));

        for (int y = 0; y < h; y++)
        {
            int aRow = y * aRowBytes;
            int dRow = y * dRowBytes;
            float vf = ((y + 0.5f) / h) * relScaleY;
            int my = (int)((vf - MathF.Floor(vf)) * mh);
            if ((uint)my >= (uint)mh) my = mh - 1;
            int mRow = my * mRowBytes;

            for (int x = 0; x < w; x++)
            {
                int ai = aRow + x * 4;
                int di = dRow + x * 4;

                int outA;
                if (useAlphaChannel)
                {
                    outA = aSpan[ai + 3];
                }
                else
                {
                    byte ab = aSpan[ai];
                    byte ag = aSpan[ai + 1];
                    byte ar = aSpan[ai + 2];
                    int maxA = ar > ag ? (ar > ab ? ar : ab) : (ag > ab ? ag : ab);
                    outA = maxA <= 4 ? 0 : Math.Min(255, ((maxA - 4) * 255 + 125) / 251);
                }

                if (outA == 0)
                {
                    dSpan[di] = 0;
                    dSpan[di + 1] = 0;
                    dSpan[di + 2] = 0;
                    dSpan[di + 3] = 0;
                    continue;
                }

                float uf = ((x + 0.5f) / w) * relScaleX;
                int mx = (int)((uf - MathF.Floor(uf)) * mw);
                if ((uint)mx >= (uint)mw) mx = mw - 1;
                int mi = mRow + mx * 4;

                byte mb = mSpan[mi];
                byte mg = mSpan[mi + 1];
                byte mr = mSpan[mi + 2];
                if (mainStats.IsRedOnlyMask)
                {
                    mb = mr;
                    mg = mr;
                }

                int mMax = mr > mg ? (mr > mb ? mr : mb) : (mg > mb ? mg : mb);
                int mMin = mr < mg ? (mr < mb ? mr : mb) : (mg < mb ? mg : mb);

                int rgbB, rgbG, rgbR;
                int modulatedA;
                if (mainIsDarkBgSprite)
                {
                    // _Main is itself a dark-background sprite (e.g. lightning/sparks on black):
                    // never lift black background to gray; multiply _Main luminance with _Alpha mask cleanly.
                    int mainA = mMax <= 4 ? 0 : Math.Min(255, ((mMax - 4) * 255 + 125) / 251);
                    modulatedA = (mainA * outA + 127) / 255;
                    if (modulatedA == 0)
                    {
                        dSpan[di] = 0;
                        dSpan[di + 1] = 0;
                        dSpan[di + 2] = 0;
                        dSpan[di + 3] = 0;
                        continue;
                    }
                    if (mMax - mMin <= 14)
                    {
                        rgbB = rgbG = rgbR = 255;
                    }
                    else
                    {
                        rgbB = Math.Min(255, (mb * 255 + (mMax >> 1)) / mMax);
                        rgbG = Math.Min(255, (mg * 255 + (mMax >> 1)) / mMax);
                        rgbR = Math.Min(255, (mr * 255 + (mMax >> 1)) / mMax);
                    }
                }
                else
                {
                    // Seamless tiling noise _Main inside silhouette _Alpha mask (e.g. fire/smoke puffs)
                    if (mMax - mMin <= 14)
                    {
                        int detail = 135 + ((mMax * 120 + 127) / 255);
                        rgbB = rgbG = rgbR = Math.Min(255, detail);
                    }
                    else
                    {
                        rgbB = Math.Min(255, 64 + ((mb * 191 + 127) / 255));
                        rgbG = Math.Min(255, 64 + ((mg * 191 + 127) / 255));
                        rgbR = Math.Min(255, 64 + ((mr * 191 + 127) / 255));
                    }

                    modulatedA = (outA * (165 + ((mMax * 90 + 127) / 255)) + 127) / 255;
                }
                modulatedA = Math.Clamp(modulatedA, 0, 255);

                dSpan[di] = (byte)((rgbB * modulatedA + 127) / 255);
                dSpan[di + 1] = (byte)((rgbG * modulatedA + 127) / 255);
                dSpan[di + 2] = (byte)((rgbR * modulatedA + 127) / 255);
                dSpan[di + 3] = (byte)modulatedA;
            }
        }

        return DownscaleIfOversized(result);
    }

    public static ParticleBlendMode DetectBlendMode(Material? material, string shaderName, Shader? shader = null)
    {
        string matName = material?.m_Name ?? string.Empty;
        bool isDarkSmokeMat = IsDarkSmokeMaterialName(matName);

        if (material != null && TryResolveShaderLabBlendState(shader, material, out var shaderLabBlend))
        {
            return shaderLabBlend;
        }
        if (material == null && TryResolveShaderLabBlendState(shader, null, out var fixedShaderBlend))
        {
            return fixedShaderBlend;
        }

        if (material != null)
        {
            // Explicit GPU blend factor floats / ints (_DstBlend, _SrcBlend, _BUILTIN_*, _Blend, _Mode, _BlendMode)
            bool hasSrc = TryGetMaterialScalar(material, "_SrcBlend", out float srcBlend)
                || TryGetMaterialScalar(material, "_SrcBlendFactor", out srcBlend)
                || TryGetMaterialScalar(material, "_BUILTIN_SrcBlend", out srcBlend);
            bool hasDst = TryGetMaterialScalar(material, "_DstBlend", out float dstBlend)
                || TryGetMaterialScalar(material, "_DstBlendFactor", out dstBlend)
                || TryGetMaterialScalar(material, "_BUILTIN_DstBlend", out dstBlend);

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
                    if (src == 1)
                    {
                        if (isDarkSmokeMat)
                        {
                            return ParticleBlendMode.AlphaBlend;
                        }
                        if (HasStrongHdrEmissiveGlow(material, matName))
                        {
                            return ParticleBlendMode.Additive;
                        }
                        return ParticleBlendMode.PremultipliedAlpha;
                    }
                    return ParticleBlendMode.AlphaBlend;
                }
            }

            // Built-in Particles/Standard Unlit & Standard Surface (_Mode: 2/3=Fade/Transparent, 4=Additive, 6=Modulate)
            if (TryGetMaterialScalar(material, "_Mode", out float builtinMode))
            {
                int bmStd = (int)MathF.Round(builtinMode);
                if (bmStd == 4) return ParticleBlendMode.Additive;
                if (bmStd == 6) return ParticleBlendMode.Multiply;
            }

            bool shaderDeclaresExplicitBlend = ContainsAnyToken(shaderName, "Additive", "SoftAdditive", "LinearDodge", "Multiply", "Premultiply", "Premul");
            if (TryGetMaterialScalar(material, "_Blend", out float urpBlend)
                || TryGetMaterialScalar(material, "_BUILTIN_Blend", out urpBlend))
            {
                int b = (int)MathF.Round(urpBlend);
                switch (b)
                {
                    case 1: return ParticleBlendMode.PremultipliedAlpha;
                    case 2: return ParticleBlendMode.Additive;
                    case 3: return ParticleBlendMode.Multiply;
                    case 0:
                        if (!shaderDeclaresExplicitBlend)
                        {
                            return ParticleBlendMode.AlphaBlend;
                        }
                        break;
                }
            }

            if (TryGetMaterialScalar(material, "_BlendMode", out float blendModeVal))
            {
                int bm = (int)MathF.Round(blendModeVal);
                if (bm == 1) return ParticleBlendMode.Additive;
                if (bm == 4) return ParticleBlendMode.PremultipliedAlpha;
            }

            // Shader keywords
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

        // 4. Heuristic from explicit shader name first, then material name
        // IMPORTANT: Check "Premultiply"/"Premul" BEFORE "Multiply" because "Premultiply" contains "Multiply"!
        if (!string.IsNullOrWhiteSpace(shaderName))
        {
            if (ContainsAnyToken(shaderName, "Premultiply", "Premul"))
            {
                return ParticleBlendMode.PremultipliedAlpha;
            }
            if (ContainsAnyToken(shaderName, "Additive", "SoftAdditive", "LinearDodge", "AddSmooth", "AddTrail")
                || ContainsStandaloneWord(shaderName, "Add"))
            {
                return ParticleBlendMode.Additive;
            }
            if (ContainsAnyToken(shaderName, "Multiply") || ContainsStandaloneWord(shaderName, "Mul"))
            {
                return ParticleBlendMode.Multiply;
            }
            if (ContainsAnyToken(shaderName, "Alpha Blend", "AlphaBlend", "AlphaBlended"))
            {
                return ParticleBlendMode.AlphaBlend;
            }
        }

        if (isDarkSmokeMat)
        {
            return ParticleBlendMode.AlphaBlend;
        }
        if (ContainsAnyToken(matName, "Premultiply", "Premul"))
        {
            return ParticleBlendMode.PremultipliedAlpha;
        }
        if (ContainsAnyToken(matName, "Additive", "SoftAdditive", "LinearDodge", "AddTrail", "Glow", "Beam", "Spark", "Fire", "Flame", "Lightning", "Flare", "Laser", "Energy")
            || ContainsStandaloneWord(matName, "Add"))
        {
            return ParticleBlendMode.Additive;
        }
        if (ContainsAnyToken(matName, "Multiply") || ContainsStandaloneWord(matName, "Mul"))
        {
            return ParticleBlendMode.Multiply;
        }

        return ParticleBlendMode.AlphaBlend;
    }

    private static bool IsDarkSmokeMaterialName(string? materialName)
    {
        if (string.IsNullOrWhiteSpace(materialName))
        {
            return false;
        }

        return ContainsAnyToken(materialName, "Black", "Smoke", "Dark", "Shadow", "Ink", "Ash", "Dust", "Soot", "Mist", "Fog", "Cloud", "Steam");
    }

    private static bool HasStrongHdrEmissiveGlow(Material material, string materialName)
    {
        if (TryGetMaterialScalar(material, "_Power_Luminance", out float powerLum) && powerLum >= 20f)
        {
            return true;
        }
        if (TryGetMaterialScalar(material, "_PowerLuminance", out float powerLum2) && powerLum2 >= 20f)
        {
            return true;
        }
        if (TryGetMaterialScalar(material, "_EmissiveIntensity", out float emissiveInt) && emissiveInt >= 4f)
        {
            return true;
        }

        var colors = material.m_SavedProperties?.m_Colors;
        if (colors != null)
        {
            for (int i = 0; i < colors.Length; i++)
            {
                string k = colors[i].Key;
                if (string.Equals(k, "_Color", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "_MainColor", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "_MainTexColor", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "_EmissiveColor", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(k, "_HDRColor", StringComparison.OrdinalIgnoreCase))
                {
                    var c = colors[i].Value;
                    float peak = MathF.Max(c.R, MathF.Max(c.G, c.B));
                    if (peak >= 4.0f)
                    {
                        return true;
                    }
                }
            }
        }

        return ContainsAnyToken(materialName, "Fire", "Flame", "Glow", "Spark", "Ember", "Beam", "Laser", "Flare", "Lightning");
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
            var tris = new List<int>(totalTris * 3);
            for (int t = 0; t < totalTris; t++)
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

            var normals = new NumVec3[vertCount];
            if (mesh.m_Normals is { Length: >= 3 } rawNormals && rawNormals.Length >= vertCount * 3)
            {
                for (int i = 0; i < vertCount; i++)
                {
                    var n = new NumVec3(rawNormals[i * 3], rawNormals[i * 3 + 1], rawNormals[i * 3 + 2]);
                    float lenSq = n.LengthSquared();
                    normals[i] = float.IsFinite(lenSq) && lenSq > 1e-8f ? n / MathF.Sqrt(lenSq) : NumVec3.UnitY;
                }
            }
            else
            {
                for (int t = 0; t + 2 < tris.Count; t += 3)
                {
                    int i0 = tris[t];
                    int i1 = tris[t + 1];
                    int i2 = tris[t + 2];
                    var face = NumVec3.Cross(vertices[i1] - vertices[i0], vertices[i2] - vertices[i0]);
                    normals[i0] += face;
                    normals[i1] += face;
                    normals[i2] += face;
                }
                for (int i = 0; i < vertCount; i++)
                {
                    float lenSq = normals[i].LengthSquared();
                    normals[i] = float.IsFinite(lenSq) && lenSq > 1e-8f ? normals[i] / MathF.Sqrt(lenSq) : NumVec3.UnitY;
                }
            }

            return new ParticleMeshWireframe
            {
                Vertices = vertices,
                Normals = normals,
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

    private static Mesh? TryResolveMeshFromOwnerGameObject(GameObject ownerGo, ParticleAssetResolver? resolver)
    {
        if (ownerGo.m_MeshFilter?.m_Mesh is { IsNull: false } directMeshPtr)
        {
            if (ResolvePPtr(ownerGo.m_MeshFilter.assetsFile ?? ownerGo.assetsFile, directMeshPtr.m_FileID, directMeshPtr.m_PathID, resolver) is Mesh directMesh)
            {
                return directMesh;
            }
        }

        if (ownerGo.m_Components != null)
        {
            for (int i = 0; i < ownerGo.m_Components.Length; i++)
            {
                var ptr = ownerGo.m_Components[i];
                if (ptr == null || ptr.IsNull)
                {
                    continue;
                }
                if (ResolvePPtr(ownerGo.assetsFile, ptr.m_FileID, ptr.m_PathID, resolver) is MeshFilter mf
                    && mf.m_Mesh is { IsNull: false } mfPtr
                    && ResolvePPtr(mf.assetsFile ?? ownerGo.assetsFile, mfPtr.m_FileID, mfPtr.m_PathID, resolver) is Mesh mfMesh)
                {
                    return mfMesh;
                }
            }
        }

        return null;
    }

    private static ParticleMeshWireframe CreateFallbackMeshParticleGeometry()
    {
        // Unit crossed-plane / quad fallback for Mesh-mode emitters whose m_Mesh slot is unset or bound at runtime.
        return new ParticleMeshWireframe
        {
            Vertices = new[]
            {
                new NumVec3(-0.5f, -0.5f, 0f),
                new NumVec3(0.5f, -0.5f, 0f),
                new NumVec3(0.5f, 0.5f, 0f),
                new NumVec3(-0.5f, 0.5f, 0f),
                new NumVec3(0f, -0.5f, -0.5f),
                new NumVec3(0f, -0.5f, 0.5f),
                new NumVec3(0f, 0.5f, 0.5f),
                new NumVec3(0f, 0.5f, -0.5f)
            },
            TriangleIndices = new[]
            {
                0, 1, 2, 0, 2, 3,
                4, 5, 6, 4, 6, 7
            },
            UVs = new[]
            {
                new NumVec2(0f, 0f),
                new NumVec2(1f, 0f),
                new NumVec2(1f, 1f),
                new NumVec2(0f, 1f),
                new NumVec2(0f, 0f),
                new NumVec2(1f, 0f),
                new NumVec2(1f, 1f),
                new NumVec2(0f, 1f)
            },
            Normals = new[]
            {
                NumVec3.UnitZ, NumVec3.UnitZ, NumVec3.UnitZ, NumVec3.UnitZ,
                NumVec3.UnitX, NumVec3.UnitX, NumVec3.UnitX, NumVec3.UnitX
            },
            BoundsRadius = 0.7071f
        };
    }

    private static bool IsUnityBuiltInDefaultMaterial(string? materialName, string? shaderName)
    {
        if (!string.IsNullOrWhiteSpace(materialName))
        {
            if (materialName.Equals("Sprites-Default", StringComparison.OrdinalIgnoreCase)
                || materialName.Equals("Default-Line", StringComparison.OrdinalIgnoreCase)
                || materialName.Equals("Default-Particle", StringComparison.OrdinalIgnoreCase)
                || materialName.Equals("Default-ParticleSystem", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(shaderName))
        {
            if (shaderName.Equals("Sprites/Default", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("Particles/Standard Unlit", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static SKBitmap CreateBuiltInSoftRibbonBitmap(int width, int height)
    {
        var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var span = bmp.GetPixelSpan();
        int rowBytes = bmp.RowBytes;
        for (int y = 0; y < height; y++)
        {
            float v = (y + 0.5f) / height;
            float edgeDist = MathF.Abs(v - 0.5f) * 2f;
            float falloff = Math.Clamp(1f - edgeDist * edgeDist, 0f, 1f);
            byte a = (byte)Math.Clamp((int)MathF.Round(falloff * 255f), 0, 255);
            int row = y * rowBytes;
            for (int x = 0; x < width; x++)
            {
                int i = row + x * 4;
                span[i] = a;
                span[i + 1] = a;
                span[i + 2] = a;
                span[i + 3] = a;
            }
        }
        return bmp;
    }

    private static SKBitmap CreateBuiltInSoftParticleBitmap(int size)
    {
        var bmp = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        var span = bmp.GetPixelSpan();
        int rowBytes = bmp.RowBytes;
        float half = size * 0.5f;
        for (int y = 0; y < size; y++)
        {
            float dy = (y + 0.5f - half) / half;
            int row = y * rowBytes;
            for (int x = 0; x < size; x++)
            {
                float dx = (x + 0.5f - half) / half;
                float r2 = dx * dx + dy * dy;
                float falloff = r2 >= 1f ? 0f : MathF.Pow(1f - r2, 1.5f);
                byte a = (byte)Math.Clamp((int)MathF.Round(falloff * 255f), 0, 255);
                int i = row + x * 4;
                span[i] = a;
                span[i + 1] = a;
                span[i + 2] = a;
                span[i + 3] = a;
            }
        }
        return bmp;
    }

    private static NumVec3 SanitizeRootPreviewScale(NumVec3 scale)
    {
        float ax = float.IsFinite(scale.X) ? MathF.Abs(scale.X) : 0f;
        float ay = float.IsFinite(scale.Y) ? MathF.Abs(scale.Y) : 0f;
        float az = float.IsFinite(scale.Z) ? MathF.Abs(scale.Z) : 0f;
        if (ax < 1e-4f && ay < 1e-4f && az < 1e-4f)
        {
            return NumVec3.One;
        }
        return scale;
    }

    private static void CollectReferencedSubEmitters(
        List<ParticleEmitterSpec> emitters,
        List<SerializedFile?> emitterSourceFiles,
        Dictionary<string, SKBitmap> textures,
        Dictionary<string, ParticleMeshWireframe?> meshCache,
        ParticleAssetResolver? resolver)
    {
        if (emitters.Count == 0)
        {
            return;
        }

        var existing = new HashSet<(SerializedFile?, long)>();
        for (int i = 0; i < emitters.Count; i++)
        {
            if (emitters[i].ParticleSystemPathId != 0)
            {
                existing.Add((emitterSourceFiles[i], emitters[i].ParticleSystemPathId));
            }
        }

        // BFS over newly discovered external/sibling sub-emitter ParticleSystems (cycle-guarded by existing set)
        for (int i = 0; i < emitters.Count; i++)
        {
            var spec = emitters[i];
            var ownerFile = emitterSourceFiles[i];
            if (!spec.SubEmitters.Enabled || spec.SubEmitters.SubEmitters.Count == 0 || ownerFile == null)
            {
                continue;
            }

            for (int s = 0; s < spec.SubEmitters.SubEmitters.Count; s++)
            {
                var sub = spec.SubEmitters.SubEmitters[s];
                if (sub.TargetParticleSystemPathId == 0)
                {
                    continue;
                }

                var targetObj = ResolvePPtr(ownerFile, sub.TargetFileId, sub.TargetParticleSystemPathId, resolver);
                if (targetObj == null || targetObj.type != ClassIDType.ParticleSystem)
                {
                    continue;
                }

                if (!existing.Add((targetObj.assetsFile, targetObj.m_PathID)))
                {
                    continue;
                }

                string subName = $"SubEmitter_{targetObj.m_PathID}";
                long subGoPathId = 0;
                bool subActive = true;
                NumVec3 subLocalPos = NumVec3.Zero;
                NumQuat subLocalRot = NumQuat.Identity;
                NumVec3 subLocalScale = NumVec3.One;
                NumMat4 subWorldMatrix = spec.WorldMatrix;
                AsObject? subRendererObj = null;

                var subOwnerGo = TryResolveOwnerGameObject(targetObj, resolver);
                if (subOwnerGo != null)
                {
                    if (!string.IsNullOrWhiteSpace(subOwnerGo.m_Name))
                    {
                        subName = subOwnerGo.m_Name;
                    }
                    subGoPathId = subOwnerGo.m_PathID;
                    subActive = subOwnerGo.m_IsActive;
                    FindGameObjectParticleComponents(subOwnerGo, resolver, out _, out subRendererObj, out var subTr);
                    if (subTr != null)
                    {
                        ExtractTransform(subTr, out subLocalPos, out subLocalRot, out subLocalScale);
                        subWorldMatrix = BuildLocalMatrix(NumVec3.Zero, subLocalRot, SanitizeRootPreviewScale(subLocalScale));
                    }
                }

                var subSpec = BuildEmitterSpec(
                    subName,
                    subGoPathId,
                    targetObj,
                    subRendererObj,
                    subActive,
                    subLocalPos,
                    subLocalRot,
                    subLocalScale,
                    subWorldMatrix,
                    textures,
                    meshCache,
                    resolver,
                    subOwnerGo);

                emitters.Add(subSpec);
                emitterSourceFiles.Add(targetObj.assetsFile);
            }
        }
    }

    /// <summary>
    /// Resolves <see cref="ParticleSubModule"/> target PathIDs to indices within <paramref name="emitters"/>
    /// and marks emitters targeted by active Birth/Death sub-emitter triggers with <see cref="ParticleEmitterSpec.IsSubEmitterTarget"/>.
    /// </summary>
    public static IReadOnlyList<ParticleEmitterSpec> LinkSubEmitters(IReadOnlyList<ParticleEmitterSpec> emitters)
    {
        ArgumentNullException.ThrowIfNull(emitters);
        var copy = new List<ParticleEmitterSpec>(emitters);
        var files = new List<SerializedFile?>(copy.Count);
        for (int i = 0; i < copy.Count; i++)
        {
            files.Add(null);
        }
        ResolveSubEmitterLinks(copy, files, resolver: null);
        return copy;
    }

    private static void ResolveSubEmitterLinks(
        List<ParticleEmitterSpec> emitters,
        List<SerializedFile?> emitterSourceFiles,
        ParticleAssetResolver? resolver = null)
    {
        int count = emitters.Count;
        if (count == 0)
        {
            return;
        }

        var byFileAndPath = new Dictionary<(SerializedFile?, long), int>();
        var byPathOnly = new Dictionary<long, int>();
        for (int i = 0; i < count; i++)
        {
            long pid = emitters[i].ParticleSystemPathId;
            if (pid != 0)
            {
                byFileAndPath.TryAdd((emitterSourceFiles[i], pid), i);
                byPathOnly.TryAdd(pid, i);
            }
        }

        var isSubTarget = new bool[count];
        var updatedSubModules = new ParticleSubModule?[count];

        for (int i = 0; i < count; i++)
        {
            var spec = emitters[i];
            if (!spec.SubEmitters.Enabled || spec.SubEmitters.SubEmitters.Count == 0)
            {
                continue;
            }

            var resolvedEntries = new List<ParticleSubEmitterSpec>(spec.SubEmitters.SubEmitters.Count);
            bool anyChanged = false;
            for (int s = 0; s < spec.SubEmitters.SubEmitters.Count; s++)
            {
                var entry = spec.SubEmitters.SubEmitters[s];
                int targetIdx = entry.TargetEmitterIndex;
                if ((uint)targetIdx >= (uint)count && entry.TargetParticleSystemPathId != 0)
                {
                    if (entry.TargetFileId == 0 && byFileAndPath.TryGetValue((emitterSourceFiles[i], entry.TargetParticleSystemPathId), out int exactIdx))
                    {
                        targetIdx = exactIdx;
                    }
                    else
                    {
                        SerializedFile? resolvedTargetFile = null;
                        if (entry.TargetFileId > 0 && emitterSourceFiles[i] != null)
                        {
                            var resolvedObj = ResolvePPtr(emitterSourceFiles[i], entry.TargetFileId, entry.TargetParticleSystemPathId, resolver);
                            resolvedTargetFile = resolvedObj?.assetsFile;
                        }

                        if (resolvedTargetFile != null
                            && byFileAndPath.TryGetValue((resolvedTargetFile, entry.TargetParticleSystemPathId), out int extExactIdx))
                        {
                            targetIdx = extExactIdx;
                        }
                        else if (byPathOnly.TryGetValue(entry.TargetParticleSystemPathId, out int pathIdx))
                        {
                            targetIdx = pathIdx;
                        }
                    }
                }

                if (targetIdx != entry.TargetEmitterIndex)
                {
                    anyChanged = true;
                    resolvedEntries.Add(new ParticleSubEmitterSpec
                    {
                        TargetEmitterIndex = targetIdx,
                        TargetFileId = entry.TargetFileId,
                        TargetParticleSystemPathId = entry.TargetParticleSystemPathId,
                        EventType = entry.EventType,
                        InheritColor = entry.InheritColor,
                        InheritSize = entry.InheritSize,
                        InheritRotation = entry.InheritRotation,
                        InheritLifetime = entry.InheritLifetime,
                        EmitProbability = entry.EmitProbability
                    });
                }
                else
                {
                    resolvedEntries.Add(entry);
                }

                if ((uint)targetIdx < (uint)count && targetIdx != i
                    && (entry.EventType == ParticleSubEmitterEventType.Birth || entry.EventType == ParticleSubEmitterEventType.Death))
                {
                    isSubTarget[targetIdx] = true;
                }
            }

            if (anyChanged)
            {
                updatedSubModules[i] = new ParticleSubModule
                {
                    Enabled = spec.SubEmitters.Enabled,
                    SubEmitters = resolvedEntries
                };
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (updatedSubModules[i] == null && !isSubTarget[i])
            {
                continue;
            }

            var e = emitters[i];
            emitters[i] = new ParticleEmitterSpec
            {
                Name = e.Name,
                GameObjectPathId = e.GameObjectPathId,
                ParticleSystemPathId = e.ParticleSystemPathId,
                IsActiveInHierarchy = e.IsActiveInHierarchy,
                IsRendererEnabled = e.IsRendererEnabled,
                UsedStrippedFallback = e.UsedStrippedFallback,
                LocalPosition = e.LocalPosition,
                LocalRotation = e.LocalRotation,
                LocalScale = e.LocalScale,
                WorldMatrix = e.WorldMatrix,
                Duration = e.Duration,
                SimulationSpeed = e.SimulationSpeed,
                Looping = e.Looping,
                Prewarm = e.Prewarm,
                PlayOnAwake = e.PlayOnAwake,
                StartDelay = e.StartDelay,
                StartLifetime = e.StartLifetime,
                StartSpeed = e.StartSpeed,
                Size3D = e.Size3D,
                StartSizeX = e.StartSizeX,
                StartSizeY = e.StartSizeY,
                StartSizeZ = e.StartSizeZ,
                Rotation3D = e.Rotation3D,
                StartRotationX = e.StartRotationX,
                StartRotationY = e.StartRotationY,
                StartRotationZ = e.StartRotationZ,
                StartColor = e.StartColor,
                GravityModifier = e.GravityModifier,
                WorldSimulationSpace = e.WorldSimulationSpace,
                ScalingMode = e.ScalingMode,
                MaxParticles = e.MaxParticles,
                RandomSeed = e.RandomSeed,
                AutoRandomSeed = e.AutoRandomSeed,
                EmissionEnabled = e.EmissionEnabled,
                RateOverTime = e.RateOverTime,
                RateOverDistance = e.RateOverDistance,
                Bursts = e.Bursts,
                ShapeEnabled = e.ShapeEnabled,
                ShapeType = e.ShapeType,
                Radius = e.Radius,
                RadiusThickness = e.RadiusThickness,
                AngleDegrees = e.AngleDegrees,
                Length = e.Length,
                ArcDegrees = e.ArcDegrees,
                DonutRadius = e.DonutRadius,
                ShapePosition = e.ShapePosition,
                ShapeRotationDegrees = e.ShapeRotationDegrees,
                ShapeScale = e.ShapeScale,
                BoxThickness = e.BoxThickness,
                RandomDirectionAmount = e.RandomDirectionAmount,
                SphericalDirectionAmount = e.SphericalDirectionAmount,
                RandomPositionAmount = e.RandomPositionAmount,
                ShapeMeshFileId = e.ShapeMeshFileId,
                ShapeMeshPathId = e.ShapeMeshPathId,
                ShapeMeshRendererFileId = e.ShapeMeshRendererFileId,
                ShapeMeshRendererPathId = e.ShapeMeshRendererPathId,
                ShapeSkinnedMeshRendererFileId = e.ShapeSkinnedMeshRendererFileId,
                ShapeSkinnedMeshRendererPathId = e.ShapeSkinnedMeshRendererPathId,
                ShapeSpriteFileId = e.ShapeSpriteFileId,
                ShapeSpritePathId = e.ShapeSpritePathId,
                ShapeSpriteRendererFileId = e.ShapeSpriteRendererFileId,
                ShapeSpriteRendererPathId = e.ShapeSpriteRendererPathId,
                ShapeMesh = e.ShapeMesh,
                ShapeSprite = e.ShapeSprite,
                Velocity = e.Velocity,
                ClampVelocity = e.ClampVelocity,
                Force = e.Force,
                ColorOverLifetime = e.ColorOverLifetime,
                SizeOverLifetime = e.SizeOverLifetime,
                RotationOverLifetime = e.RotationOverLifetime,
                Noise = e.Noise,
                TextureSheetAnimation = e.TextureSheetAnimation,
                Collision = e.Collision,
                Trigger = e.Trigger,
                Lights = e.Lights,
                Trails = e.Trails,
                SubEmitters = updatedSubModules[i] ?? e.SubEmitters,
                IsSubEmitterTarget = isSubTarget[i] || e.IsSubEmitterTarget,
                RenderMode = e.RenderMode,
                RenderAlignment = e.RenderAlignment,
                SortMode = e.SortMode,
                MeshDistribution = e.MeshDistribution,
                MeshWeighting = e.MeshWeighting,
                CameraVelocityScale = e.CameraVelocityScale,
                LengthScale = e.LengthScale,
                VelocityScale = e.VelocityScale,
                MinParticleSize = e.MinParticleSize,
                MaxParticleSize = e.MaxParticleSize,
                SortingFudge = e.SortingFudge,
                SortingLayerID = e.SortingLayerID,
                NormalDirection = e.NormalDirection,
                ShadowBias = e.ShadowBias,
                Pivot = e.Pivot,
                Flip = e.Flip,
                AllowRoll = e.AllowRoll,
                FreeformStretching = e.FreeformStretching,
                RotateWithStretchDirection = e.RotateWithStretchDirection,
                MaskInteraction = e.MaskInteraction,
                SortingOrder = e.SortingOrder,
                RenderQueue = e.RenderQueue,
                MaterialName = e.MaterialName,
                ShaderName = e.ShaderName,
                DetectedBlendMode = e.DetectedBlendMode,
                MaterialTint = e.MaterialTint,
                TextureKey = e.TextureKey,
                BumpTextureKey = e.BumpTextureKey,
                TextureScale = e.TextureScale,
                TextureOffset = e.TextureOffset,
                IsDistortionOnly = e.IsDistortionOnly,
                SoftParticlesEnabled = e.SoftParticlesEnabled,
                SoftParticleInvFade = e.SoftParticleInvFade,
                DistortionEnabled = e.DistortionEnabled,
                DistortionStrength = e.DistortionStrength,
                DistortionBlend = e.DistortionBlend,
                BumpScale = e.BumpScale,
                IsLitMaterial = e.IsLitMaterial,
                MeshPreview = e.MeshPreview,
                Meshes = e.Meshes,
                ModuleSummary = e.ModuleSummary
            };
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

        bool anyActiveEmitting = false;
        for (int i = 0; i < emitters.Count; i++)
        {
            var e = emitters[i];
            if (e.IsActiveInHierarchy && e.IsRendererEnabled && e.EmissionEnabled)
            {
                anyActiveEmitting = true;
                break;
            }
        }

        for (int i = 0; i < emitters.Count; i++)
        {
            var e = emitters[i];
            if (e.UsedStrippedFallback)
            {
                hasStripped = true;
            }

            if (anyActiveEmitting && (!e.IsActiveInHierarchy || !e.IsRendererEnabled || !e.EmissionEnabled))
            {
                continue;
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
            boundsRadius = MathF.Max(0.25f, (maxB - minB).Length() * 0.5f);
        }

        float suggestedDuration = maxDuration > 1e-4f
            ? maxDuration
            : 5f;

        // Refine camera framing bounds using a fast deterministic simulation probe so VFX of any
        // transform scale (0.1x sparks up to 200x boss-arena fire) frame snugly in the viewport.
        if (emitters.Count > 0 && TryMeasureSimulatedBounds(emitters, suggestedDuration, out var simCenter, out var simRadius))
        {
            boundsCenter = simCenter;
            boundsRadius = simRadius;
        }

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

    private static bool TryMeasureSimulatedBounds(
        IReadOnlyList<ParticleEmitterSpec> emitters,
        float suggestedDuration,
        out NumVec3 center,
        out float radius)
    {
        center = NumVec3.Zero;
        radius = 3f;

        var probeDoc = new ParticleEffectDocument
        {
            Emitters = emitters,
            Textures = new Dictionary<string, SKBitmap>(0),
            SuggestedDuration = suggestedDuration
        };

        var sim = new ParticleSystemSimulator(probeDoc) { IsLooping = true };
        var samples = new List<(NumVec3 Pos, float HalfSize)>(256);

        static void CollectActiveSamples(
            ParticleSystemSimulator simulator,
            IReadOnlyList<ParticleEmitterSpec> specs,
            List<(NumVec3 Pos, float HalfSize)> dest)
        {
            for (int e = 0; e < specs.Count; e++)
            {
                if (!simulator.IsEmitterEnabled(e))
                {
                    continue;
                }
                var parts = simulator.GetEmitterParticles(e);
                var spec = specs[e];
                for (int p = 0; p < parts.Length; p++)
                {
                    ref readonly var part = ref parts[p];
                    if (!part.Alive)
                    {
                        continue;
                    }
                    if (!float.IsFinite(part.Position.X) || !float.IsFinite(part.Position.Y) || !float.IsFinite(part.Position.Z))
                    {
                        continue;
                    }
                    float hs;
                    if (spec.RenderMode == ParticleRenderMode.Mesh && spec.MeshPreview != null)
                    {
                        float maxDim = MathF.Max(MathF.Abs(part.Size.X), MathF.Max(MathF.Abs(part.Size.Y), MathF.Abs(part.Size.Z)));
                        hs = maxDim * MathF.Max(0.05f, spec.MeshPreview.BoundsRadius);
                    }
                    else
                    {
                        hs = MathF.Max(MathF.Abs(part.Size.X), MathF.Abs(part.Size.Y)) * 0.55f;
                    }
                    dest.Add((part.Position, float.IsFinite(hs) ? hs : 0.1f));
                }
            }
        }

        // Capture prewarmed or t=0 burst particles before stepping
        if (sim.ActiveParticleCount > 0)
        {
            CollectActiveSamples(sim, emitters, samples);
        }

        float maxStartLifetime = 0f;
        for (int e = 0; e < emitters.Count; e++)
        {
            if (!sim.IsEmitterEnabled(e))
            {
                continue;
            }
            float lt = Math.Clamp(emitters[e].StartLifetime.EstimateMaxValue(), 0f, 4f);
            if (lt > maxStartLifetime) maxStartLifetime = lt;
        }

        // Probe far enough into the effect (at least 1.0s / 65% of duration or particle lifetime) so low-rate
        // and grow-over-lifetime emitters produce mature particles for accurate camera framing.
        float probeEnd = Math.Clamp(MathF.Max(suggestedDuration * 0.65f, maxStartLifetime * 0.65f), 1.0f, 2.6f);
        const int steps = 24;
        float dt = probeEnd / steps;
        for (int s = 0; s < steps; s++)
        {
            sim.Step(dt);
            if (s == 3 || s == 7 || s == 11 || s == 15 || s == 19 || s == 23)
            {
                CollectActiveSamples(sim, emitters, samples);
            }
        }

        static bool HasMatureSampleExtent(List<(NumVec3 Pos, float HalfSize)> list)
        {
            if (list.Count == 0) return false;
            var p0 = list[0].Pos;
            for (int i = 0; i < list.Count; i++)
            {
                if ((list[i].Pos - p0).Length() + list[i].HalfSize > 1e-3f)
                {
                    return true;
                }
            }
            return false;
        }

        // Delayed / late-burst / slow-growing emitters may not reach visible extent within probeEnd.
        // Advance through the delay/growth window if the initial probe found zero or near-zero extent samples.
        if (!HasMatureSampleExtent(samples))
        {
            float maxDelay = 0f;
            for (int e = 0; e < emitters.Count; e++)
            {
                if (!sim.IsEmitterEnabled(e))
                {
                    continue;
                }
                float d = Math.Clamp(emitters[e].StartDelay.EstimateMaxValue(), 0f, 6f);
                if (d > maxDelay) maxDelay = d;
                var bursts = emitters[e].Bursts;
                for (int b = 0; b < bursts.Count; b++)
                {
                    float bt = Math.Clamp(bursts[b].Time, 0f, 6f);
                    if (bt > maxDelay) maxDelay = bt;
                }
            }

            float extraTarget = Math.Clamp(MathF.Max(maxDelay + MathF.Max(0.6f, maxStartLifetime * 0.5f), suggestedDuration), probeEnd + 1.0f, 8.0f);
            float remaining = extraTarget - probeEnd;
            const int extraSteps = 32;
            float extraDt = remaining / extraSteps;
            for (int s = 0; s < extraSteps; s++)
            {
                sim.Step(extraDt);
                if (sim.ActiveParticleCount > 0)
                {
                    CollectActiveSamples(sim, emitters, samples);
                    if (samples.Count >= 96 && HasMatureSampleExtent(samples))
                    {
                        break;
                    }
                }
            }
        }

        if (samples.Count == 0)
        {
            return false;
        }

        // Compute weighted centroid (slightly preferring core/larger particles)
        NumVec3 sumPos = NumVec3.Zero;
        double sumWeight = 0.0;
        for (int i = 0; i < samples.Count; i++)
        {
            float w = MathF.Max(0.05f, samples[i].HalfSize);
            sumPos += samples[i].Pos * w;
            sumWeight += w;
        }
        if (sumWeight <= 1e-6)
        {
            return false;
        }
        center = sumPos / (float)sumWeight;

        // Use 90th-percentile radial extent so occasional far-flung sparks do not zoom the camera out excessively
        var dists = new float[samples.Count];
        for (int i = 0; i < samples.Count; i++)
        {
            dists[i] = (samples[i].Pos - center).Length() + samples[i].HalfSize;
        }
        Array.Sort(dists);
        int p90Index = Math.Clamp((int)MathF.Floor((dists.Length - 1) * 0.90f), 0, dists.Length - 1);
        float p90Radius = dists[p90Index];

        if (!float.IsFinite(p90Radius) || p90Radius <= 1e-4f)
        {
            return false;
        }

        radius = Math.Clamp(p90Radius * 1.20f, 0.12f, 5000f);
        return true;
    }

    private static float EstimateEmitterExtent(ParticleEmitterSpec e)
    {
        float worldScale = 1f;
        if (NumMat4.Decompose(e.WorldMatrix, out var wScale, out _, out _))
        {
            worldScale = MathF.Max(0.001f, (MathF.Abs(wScale.X) + MathF.Abs(wScale.Y) + MathF.Abs(wScale.Z)) / 3f);
        }
        float localScale = MathF.Max(0.001f, (MathF.Abs(e.LocalScale.X) + MathF.Abs(e.LocalScale.Y) + MathF.Abs(e.LocalScale.Z)) / 3f);
        float particleScale = e.ScalingMode switch
        {
            1 => localScale,
            2 => 1f,
            _ => worldScale
        };

        float life = Math.Clamp(e.StartLifetime.EstimateMaxValue(), 0.2f, 5f);
        float speed = Math.Clamp(MathF.Abs(e.StartSpeed.EstimateMaxValue()), 0f, 12f);
        if (e.Velocity.Enabled)
        {
            float vx = MathF.Abs(e.Velocity.X.EstimateMaxValue());
            float vy = MathF.Abs(e.Velocity.Y.EstimateMaxValue());
            float vz = MathF.Abs(e.Velocity.Z.EstimateMaxValue());
            speed += MathF.Sqrt(vx * vx + vy * vy + vz * vz);
        }

        float sizeMult = e.SizeOverLifetime.Enabled
            ? Math.Clamp(MathF.Abs(e.SizeOverLifetime.X.EstimateMaxValue()), 0.2f, 4f)
            : 1f;
        float size = Math.Clamp(MathF.Max(MathF.Abs(e.StartSizeX.EstimateMaxValue()), MathF.Abs(e.StartSizeY.EstimateMaxValue())) * sizeMult, 0.05f, 8f) * particleScale;
        float shapeSize = MathF.Max(e.Radius, MathF.Max(e.ShapeScale.X, MathF.Max(e.ShapeScale.Y, e.ShapeScale.Z)));
        shapeSize = Math.Clamp(shapeSize, 0.1f, 15f) * (e.ScalingMode == 1 ? localScale : worldScale);
        float travel = MathF.Min(speed * life * 0.5f, 12f) * particleScale;
        return Math.Clamp(shapeSize * 0.5f + travel + size * 1.15f, 1.0f, 4000f);
    }

    // Hierarchy and PPtr helpers

    private static bool HasAnyParticleSystemInHierarchy(GameObject rootGo, ParticleAssetResolver? resolver)
    {
        var visited = new HashSet<(SerializedFile?, long)>();
        var queue = new Queue<GameObject>();
        queue.Enqueue(rootGo);

        while (queue.Count > 0)
        {
            var go = queue.Dequeue();
            if (!visited.Add((go.assetsFile, go.m_PathID)))
            {
                continue;
            }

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

    // TypeTree resolution and binary fallback readers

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

    // TypeTree dictionary parsing helpers

    private static ParticleTrailModule ParseTrailModule(OrderedDictionary? trailDict)
    {
        if (trailDict == null)
        {
            return new ParticleTrailModule();
        }

        bool enabled = ReadBool(trailDict, "enabled", false);
        int mode = Math.Clamp(ReadInt(trailDict, "mode", 0), 0, 1);
        float ratio = Math.Clamp(ReadFloat(trailDict, "ratio", 1f), 0f, 1f);
        var lifetime = ParseMinMaxCurveField(trailDict, "lifetime", 1f);
        float minVertDist = MathF.Max(1e-4f, SanitizeFinite(ReadFloat(trailDict, "minVertexDistance", 0.2f), 0.2f));
        int textureMode = Math.Clamp(ReadInt(trailDict, "textureMode", 0), 0, 3);
        var textureScale = ReadVector2(trailDict, "textureScale", NumVec2.One);
        int ribbonCount = Math.Max(1, ReadInt(trailDict, "ribbonCount", 1));
        bool worldSpace = ReadBool(trailDict, "worldSpace", true);
        bool dieWithParticles = ReadBool(trailDict, "dieWithParticles", true);
        bool sizeAffectsWidth = ReadBool(trailDict, "sizeAffectsWidth", true);
        bool sizeAffectsLifetime = ReadBool(trailDict, "sizeAffectsLifetime", false);
        bool inheritParticleColor = ReadBool(trailDict, "inheritParticleColor", true);
        bool generateLightingData = ReadBool(trailDict, "generateLightingData", false);
        bool splitSubEmitterRibbons = ReadBool(trailDict, "splitSubEmitterRibbons", false);
        bool attachRibbonsToTransform = ReadBool(trailDict, "attachRibbonsToTransform", false);
        var colorOverLifetime = ParseMinMaxGradientField(trailDict, "colorOverLifetime", NumVec4.One);
        var widthOverTrail = ParseMinMaxCurveField(trailDict, "widthOverTrail", 1f);
        var colorOverTrail = ParseMinMaxGradientField(trailDict, "colorOverTrail", NumVec4.One);

        return new ParticleTrailModule
        {
            Enabled = enabled,
            Mode = mode,
            Ratio = ratio,
            Lifetime = lifetime,
            MinVertexDistance = minVertDist,
            TextureMode = textureMode,
            TextureScale = textureScale,
            RibbonCount = ribbonCount,
            WorldSpace = worldSpace,
            DieWithParticles = dieWithParticles,
            SizeAffectsWidth = sizeAffectsWidth,
            SizeAffectsLifetime = sizeAffectsLifetime,
            InheritParticleColor = inheritParticleColor,
            GenerateLightingData = generateLightingData,
            SplitSubEmitterRibbons = splitSubEmitterRibbons,
            AttachRibbonsToTransform = attachRibbonsToTransform,
            ColorOverLifetime = colorOverLifetime,
            WidthOverTrail = widthOverTrail,
            ColorOverTrail = colorOverTrail
        };
    }

    private static ParticleTrailModule AttachTrailMaterial(ParticleTrailModule baseTrails, MaterialExtractResult? trailMat)
    {
        if (!baseTrails.Enabled || trailMat == null)
        {
            return baseTrails;
        }

        return new ParticleTrailModule
        {
            Enabled = baseTrails.Enabled,
            Mode = baseTrails.Mode,
            Ratio = baseTrails.Ratio,
            Lifetime = baseTrails.Lifetime,
            MinVertexDistance = baseTrails.MinVertexDistance,
            TextureMode = baseTrails.TextureMode,
            TextureScale = baseTrails.TextureScale,
            RibbonCount = baseTrails.RibbonCount,
            WorldSpace = baseTrails.WorldSpace,
            DieWithParticles = baseTrails.DieWithParticles,
            SizeAffectsWidth = baseTrails.SizeAffectsWidth,
            SizeAffectsLifetime = baseTrails.SizeAffectsLifetime,
            InheritParticleColor = baseTrails.InheritParticleColor,
            GenerateLightingData = baseTrails.GenerateLightingData,
            SplitSubEmitterRibbons = baseTrails.SplitSubEmitterRibbons,
            AttachRibbonsToTransform = baseTrails.AttachRibbonsToTransform,
            ColorOverLifetime = baseTrails.ColorOverLifetime,
            WidthOverTrail = baseTrails.WidthOverTrail,
            ColorOverTrail = baseTrails.ColorOverTrail,
            HasTrailMaterial = true,
            TrailMaterialName = trailMat.MaterialName,
            TrailShaderName = trailMat.ShaderName,
            TrailBlendMode = trailMat.DetectedBlendMode,
            TrailMaterialTint = trailMat.MaterialTint,
            TrailTextureKey = trailMat.TextureKey,
            TrailTextureScale = trailMat.TextureScale,
            TrailTextureOffset = trailMat.TextureOffset
        };
    }

    private static ParticleSubModule ParseSubModule(OrderedDictionary? subDict)
    {
        if (subDict == null)
        {
            return new ParticleSubModule();
        }

        bool enabled = ReadBool(subDict, "enabled", false);
        var entries = new List<ParticleSubEmitterSpec>();

        if (TryGetValue(subDict, "subEmitters", out var listObj) && listObj is IList list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not IDictionary entryDict)
                {
                    continue;
                }
                if (!TryGetValue(entryDict, "emitter", out var ptrObj) || !TryReadPPtr(ptrObj, out int fid, out long pid))
                {
                    continue;
                }
                int typeRaw = ReadInt(entryDict, "type", 0);
                int props = ReadInt(entryDict, "properties", 0);
                float prob = Math.Clamp(ReadFloat(entryDict, "emitProbability", 1f), 0f, 1f);
                var evType = Enum.IsDefined(typeof(ParticleSubEmitterEventType), typeRaw)
                    ? (ParticleSubEmitterEventType)typeRaw
                    : ParticleSubEmitterEventType.Birth;
                entries.Add(new ParticleSubEmitterSpec
                {
                    TargetEmitterIndex = -1,
                    TargetFileId = fid,
                    TargetParticleSystemPathId = pid,
                    EventType = evType,
                    InheritColor = (props & 1) != 0,
                    InheritSize = (props & 2) != 0,
                    InheritRotation = (props & 4) != 0,
                    InheritLifetime = (props & 8) != 0,
                    EmitProbability = prob
                });
            }
        }
        else
        {
            // Unity 5.3 - 5.4 legacy fixed slots
            var legacyKeys = new (string Key, ParticleSubEmitterEventType Ev)[]
            {
                ("subEmitterBirth", ParticleSubEmitterEventType.Birth),
                ("subEmitterBirth1", ParticleSubEmitterEventType.Birth),
                ("subEmitterCollision", ParticleSubEmitterEventType.Collision),
                ("subEmitterCollision1", ParticleSubEmitterEventType.Collision),
                ("subEmitterDeath", ParticleSubEmitterEventType.Death),
                ("subEmitterDeath1", ParticleSubEmitterEventType.Death)
            };
            for (int i = 0; i < legacyKeys.Length; i++)
            {
                if (TryGetValue(subDict, legacyKeys[i].Key, out var ptrObj) && TryReadPPtr(ptrObj, out int fid, out long pid))
                {
                    entries.Add(new ParticleSubEmitterSpec
                    {
                        TargetEmitterIndex = -1,
                        TargetFileId = fid,
                        TargetParticleSystemPathId = pid,
                        EventType = legacyKeys[i].Ev,
                        EmitProbability = 1f
                    });
                }
            }
        }

        return new ParticleSubModule
        {
            Enabled = enabled && entries.Count > 0,
            SubEmitters = entries
        };
    }

    private static NumVec2 ReadVector2(IDictionary? parent, string key, NumVec2 fallback)
    {
        if (parent == null || !TryGetValue(parent, key, out var obj) || obj is not IDictionary dict)
        {
            return fallback;
        }
        float x = SanitizeFinite(ReadFloat(dict, "x", fallback.X), fallback.X);
        float y = SanitizeFinite(ReadFloat(dict, "y", fallback.Y), fallback.Y);
        return new NumVec2(MathF.Abs(x) > 1e-6f ? x : fallback.X, MathF.Abs(y) > 1e-6f ? y : fallback.Y);
    }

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
                float repeatInterval = MathF.Max(0.001f, SanitizeFinite(ReadFloat(bDict, "repeatInterval", 0.01f), 0.01f));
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
            float scalar = SanitizeFinite(ReadFloat(dict, "scalar", defaultValue), defaultValue);
            float minScalar = HasKey(dict, "minScalar")
                ? SanitizeFinite(ReadFloat(dict, "minScalar", scalar), scalar)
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
        return ParticleMinMaxCurve.FromConstant(SanitizeFinite(val, defaultValue));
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
            float r = MathF.Max(0f, SanitizeFinite(ReadFloat(dict, "r", fallback.X), fallback.X));
            float g = MathF.Max(0f, SanitizeFinite(ReadFloat(dict, "g", fallback.Y), fallback.Y));
            float b = MathF.Max(0f, SanitizeFinite(ReadFloat(dict, "b", fallback.Z), fallback.Z));
            float a = Math.Clamp(SanitizeFinite(ReadFloat(dict, "a", fallback.W), fallback.W), 0f, 1f);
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
            return SanitizeFinite(ReadFloat(sub, "value", defaultValue), defaultValue);
        }
        return SanitizeFinite(ConvertToFloat(obj, defaultValue), defaultValue);
    }

    private static NumVec3 ReadVector3(IDictionary? parent, string key, NumVec3 fallback)
    {
        if (parent == null || !TryGetValue(parent, key, out var obj) || obj is not IDictionary dict)
        {
            return fallback;
        }
        return new NumVec3(
            SanitizeFinite(ReadFloat(dict, "x", fallback.X), fallback.X),
            SanitizeFinite(ReadFloat(dict, "y", fallback.Y), fallback.Y),
            SanitizeFinite(ReadFloat(dict, "z", fallback.Z), fallback.Z));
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

    private static float SanitizeFinite(float value, float fallback)
    {
        return float.IsFinite(value) ? value : fallback;
    }

    private static NumVec2 ReadVector2OrDefault(IDictionary? parent, string key, NumVec2 fallback)
    {
        if (parent == null || !TryGetValue(parent, key, out var obj) || obj is not IDictionary dict)
        {
            return fallback;
        }
        return new NumVec2(
            SanitizeFinite(ReadFloat(dict, "x", fallback.X), fallback.X),
            SanitizeFinite(ReadFloat(dict, "y", fallback.Y), fallback.Y));
    }

    private static bool TryResolveShaderLabBlendState(
        Shader? shader,
        Material? material,
        out ParticleBlendMode blendMode)
    {
        blendMode = ParticleBlendMode.AlphaBlend;
        var subShaders = shader?.m_ParsedForm?.m_SubShaders;
        if (subShaders == null || subShaders.Length == 0)
        {
            return false;
        }

        for (int s = 0; s < subShaders.Length; s++)
        {
            var passes = subShaders[s]?.m_Passes;
            if (passes == null || passes.Length == 0)
            {
                continue;
            }
            for (int p = 0; p < passes.Length; p++)
            {
                var pass = passes[p];
                var rt0 = pass?.m_State?.rtBlend is { Length: > 0 } rts ? rts[0] : null;
                if (rt0 == null)
                {
                    continue;
                }

                float srcVal = rt0.srcBlend?.val ?? 1f;
                float dstVal = rt0.destBlend?.val ?? 0f;
                string? srcName = rt0.srcBlend?.name;
                string? dstName = rt0.destBlend?.name;
                bool hasResolvedSrc = string.IsNullOrEmpty(srcName);
                bool hasResolvedDst = string.IsNullOrEmpty(dstName);

                if (!hasResolvedSrc && material != null && srcName != null)
                {
                    hasResolvedSrc = TryGetMaterialScalar(material, srcName, out srcVal);
                }
                if (!hasResolvedDst && material != null && dstName != null)
                {
                    hasResolvedDst = TryGetMaterialScalar(material, dstName, out dstVal);
                }

                if (!hasResolvedDst)
                {
                    continue;
                }

                int src = (int)MathF.Round(hasResolvedSrc ? srcVal : 5f);
                int dst = (int)MathF.Round(dstVal);
                if (dst == 1)
                {
                    blendMode = ParticleBlendMode.Additive;
                    return true;
                }
                if (dst == 2 || src == 2)
                {
                    blendMode = ParticleBlendMode.Multiply;
                    return true;
                }
                if (dst == 10)
                {
                    blendMode = src == 1 ? ParticleBlendMode.PremultipliedAlpha : ParticleBlendMode.AlphaBlend;
                    return true;
                }
            }
        }

        return false;
    }

    private static void PopulateMaterialShaderEffects(
        Material material,
        string shaderName,
        Shader? shader,
        MaterialExtractResult info,
        Dictionary<string, SKBitmap> textures,
        ParticleAssetResolver? resolver)
    {
        bool softEnabled = false;
        float invFade = 1f;
        if (TryGetMaterialScalar(material, "_SoftParticlesEnabled", out float softFlag) && softFlag > 0.5f)
        {
            softEnabled = true;
        }
        if (TryGetMaterialScalar(material, "_InvFade", out float rawInvFade) && float.IsFinite(rawInvFade) && rawInvFade > 0f)
        {
            softEnabled = true;
            invFade = rawInvFade;
        }
        if (TryGetMaterialScalar(material, "_SoftParticlesNearFadeDistance", out float nearFade)
            && TryGetMaterialScalar(material, "_SoftParticlesFarFadeDistance", out float farFade))
        {
            float span = farFade - nearFade;
            if (float.IsFinite(span) && span > 1e-4f)
            {
                softEnabled = true;
                invFade = 1f / span;
            }
        }
        if (material.m_ValidKeywords != null)
        {
            for (int i = 0; i < material.m_ValidKeywords.Length; i++)
            {
                string kw = material.m_ValidKeywords[i];
                if (string.IsNullOrEmpty(kw)) continue;
                if (kw.Contains("SOFTPARTICLES_ON", StringComparison.OrdinalIgnoreCase))
                {
                    softEnabled = true;
                }
                else if (kw.Contains("DISTORTION_ON", StringComparison.OrdinalIgnoreCase))
                {
                    info.DistortionEnabled = true;
                }
            }
        }
        info.SoftParticlesEnabled = softEnabled;
        info.SoftParticleInvFade = MathF.Max(0f, invFade);

        if (TryGetMaterialScalar(material, "_DistortionEnabled", out float distFlag) && distFlag > 0.5f)
        {
            info.DistortionEnabled = true;
        }
        if (TryGetMaterialScalar(material, "_DistortionStrength", out float distStr) && float.IsFinite(distStr))
        {
            info.DistortionStrength = MathF.Max(0f, distStr);
            if (distStr > 1e-4f)
            {
                info.DistortionEnabled = true;
            }
        }
        else if (TryGetMaterialScalar(material, "_DistortionStrengthScaled", out float distScaled) && float.IsFinite(distScaled))
        {
            info.DistortionStrength = MathF.Max(0f, distScaled);
        }
        if (TryGetMaterialScalar(material, "_DistortionBlend", out float distBlend) && float.IsFinite(distBlend))
        {
            info.DistortionBlend = Math.Clamp(distBlend, 0f, 1f);
        }
        if (TryGetMaterialScalar(material, "_BumpScale", out float bumpScale) && float.IsFinite(bumpScale))
        {
            info.BumpScale = bumpScale;
        }

        var texEnvs = material.m_SavedProperties?.m_TexEnvs;
        if (texEnvs is { Length: > 0 })
        {
            string[] bumpNames = { "_BumpMap", "_NormalMap", "_DistortTexture", "_DistortionTex" };
            for (int b = 0; b < bumpNames.Length && info.BumpTextureKey == null; b++)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (!string.Equals(texEnvs[i].Key, bumpNames[b], StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var ptr = texEnvs[i].Value?.m_Texture;
                    if (ptr is { IsNull: false }
                        && ResolvePPtr(material.assetsFile, ptr.m_FileID, ptr.m_PathID, resolver) is Texture2D bumpTex)
                    {
                        string key = $"{bumpTex.assetsFile?.fileName ?? string.Empty}:{bumpTex.m_PathID}:bump";
                        if (!textures.ContainsKey(key))
                        {
                            try
                            {
                                using var raw = bumpTex.ConvertToImage(flip: true);
                                if (raw != null)
                                {
                                    var bumpCopy = new SKBitmap(new SKImageInfo(raw.Width, raw.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                                    if (!raw.CopyTo(bumpCopy, SKColorType.Bgra8888))
                                    {
                                        using var canvas = new SKCanvas(bumpCopy);
                                        canvas.Clear(new SKColor(128, 128, 255, 255));
                                        canvas.DrawBitmap(raw, 0, 0);
                                    }
                                    textures[key] = bumpCopy;
                                }
                            }
                            catch
                            {
                                // Ignore unreadable normal map
                            }
                        }
                        if (textures.ContainsKey(key))
                        {
                            info.BumpTextureKey = key;
                        }
                        break;
                    }
                }
            }
        }

        bool isLit = false;
        if (!string.IsNullOrWhiteSpace(shaderName))
        {
            if (ContainsAnyToken(shaderName, "Unlit"))
            {
                isLit = false;
            }
            else if (ContainsAnyToken(shaderName, "Standard Surface", "Particles/Lit", "Particles/Simple Lit", "ParticleLit", "Surface", "Lit"))
            {
                isLit = true;
            }
        }
        if (!isLit && shader?.m_ParsedForm?.m_SubShaders is { Length: > 0 } subShaders)
        {
            for (int s = 0; s < subShaders.Length && !isLit; s++)
            {
                var passes = subShaders[s]?.m_Passes;
                if (passes == null) continue;
                for (int p = 0; p < passes.Length; p++)
                {
                    var tags = passes[p]?.m_State?.m_Tags?.tags;
                    if (tags == null) continue;
                    for (int t = 0; t < tags.Length; t++)
                    {
                        if (string.Equals(tags[t].Key, "LightMode", StringComparison.OrdinalIgnoreCase)
                            && ContainsAnyToken(tags[t].Value, "ForwardBase", "ForwardLit", "UniversalForward", "GBuffer", "ForwardOnly"))
                        {
                            isLit = true;
                            break;
                        }
                    }
                    if (isLit) break;
                }
            }
        }
        info.IsLitMaterial = isLit;
    }

    private static void ResolveShapeAssets(
        SerializedFile? ownerFile,
        int meshFid, long meshPid,
        int mrFid, long mrPid,
        int smrFid, long smrPid,
        int sprFid, long sprPid,
        int srFid, long srPid,
        Dictionary<string, ParticleMeshWireframe?>? meshCache,
        ParticleAssetResolver? resolver,
        out ParticleMeshWireframe? shapeMesh,
        out ParticleSpriteShapeGeometry? shapeSprite)
    {
        shapeMesh = null;
        shapeSprite = null;
        if (ownerFile == null)
        {
            return;
        }

        Mesh? resolvedMesh = null;
        if (meshPid != 0 && ResolvePPtr(ownerFile, meshFid, meshPid, resolver) is Mesh directMesh)
        {
            resolvedMesh = directMesh;
        }
        else if (mrPid != 0 && ResolvePPtr(ownerFile, mrFid, mrPid, resolver) is MeshRenderer mr)
        {
            if (mr.m_GameObject is { IsNull: false } goPtr
                && ResolvePPtr(mr.assetsFile ?? ownerFile, goPtr.m_FileID, goPtr.m_PathID, resolver) is GameObject mrGo)
            {
                resolvedMesh = TryResolveMeshFromOwnerGameObject(mrGo, resolver);
            }
        }
        else if (smrPid != 0 && ResolvePPtr(ownerFile, smrFid, smrPid, resolver) is SkinnedMeshRenderer smr
            && smr.m_Mesh is { IsNull: false } smrMeshPtr)
        {
            resolvedMesh = ResolvePPtr(smr.assetsFile ?? ownerFile, smrMeshPtr.m_FileID, smrMeshPtr.m_PathID, resolver) as Mesh;
        }

        if (resolvedMesh != null)
        {
            string key = $"{resolvedMesh.assetsFile?.fileName ?? string.Empty}:{resolvedMesh.m_PathID}";
            if (meshCache != null && meshCache.TryGetValue(key, out var cached))
            {
                shapeMesh = cached;
            }
            else
            {
                shapeMesh = ExtractMeshWireframe(resolvedMesh);
                if (meshCache != null)
                {
                    meshCache[key] = shapeMesh;
                }
            }
        }

        Sprite? resolvedSprite = null;
        if (sprPid != 0 && ResolvePPtr(ownerFile, sprFid, sprPid, resolver) is Sprite directSprite)
        {
            resolvedSprite = directSprite;
        }
        else if (srPid != 0 && ResolvePPtr(ownerFile, srFid, srPid, resolver) is SpriteRenderer sr
            && sr.m_Sprite is { IsNull: false } srPtr)
        {
            resolvedSprite = ResolvePPtr(sr.assetsFile ?? ownerFile, srPtr.m_FileID, srPtr.m_PathID, resolver) as Sprite;
        }

        if (resolvedSprite != null)
        {
            shapeSprite = ExtractSpriteShapeGeometry(resolvedSprite);
        }
    }

    private static ParticleSpriteShapeGeometry? ExtractSpriteShapeGeometry(Sprite sprite)
    {
        try
        {
            var rd = sprite.m_RD;
            if (rd == null)
            {
                return null;
            }
            if (rd.vertices is { Length: >= 3 } legacyVerts && rd.indices is { Length: >= 3 } legacyIndices)
            {
                var verts = new NumVec3[legacyVerts.Length];
                var uvs = new NumVec2[legacyVerts.Length];
                for (int i = 0; i < legacyVerts.Length; i++)
                {
                    verts[i] = new NumVec3(legacyVerts[i].pos.X, legacyVerts[i].pos.Y, legacyVerts[i].pos.Z);
                    uvs[i] = new NumVec2(legacyVerts[i].uv.X, legacyVerts[i].uv.Y);
                }
                var tris = new int[legacyIndices.Length];
                for (int i = 0; i < legacyIndices.Length; i++)
                {
                    tris[i] = legacyIndices[i];
                }
                return new ParticleSpriteShapeGeometry { Vertices = verts, TriangleIndices = tris, UVs = uvs };
            }

            float ppu = sprite.m_PixelsToUnits > 1e-4f ? sprite.m_PixelsToUnits : 100f;
            float hw = MathF.Max(0.05f, (sprite.m_Rect.width / ppu) * 0.5f);
            float hh = MathF.Max(0.05f, (sprite.m_Rect.height / ppu) * 0.5f);
            return new ParticleSpriteShapeGeometry
            {
                Vertices = new[]
                {
                    new NumVec3(-hw, -hh, 0f),
                    new NumVec3(hw, -hh, 0f),
                    new NumVec3(hw, hh, 0f),
                    new NumVec3(-hw, hh, 0f)
                },
                TriangleIndices = new[] { 0, 1, 2, 0, 2, 3 },
                UVs = new[] { new NumVec2(0f, 0f), new NumVec2(1f, 0f), new NumVec2(1f, 1f), new NumVec2(0f, 1f) }
            };
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<ParticleSpriteFrame> ParseUvSprites(
        OrderedDictionary? uvDict,
        SerializedFile? ownerFile,
        Dictionary<string, SKBitmap>? textures,
        ParticleAssetResolver? resolver)
    {
        if (uvDict == null || !TryGetValue(uvDict, "sprites", out var listObj) || listObj is not IList list || list.Count == 0)
        {
            return Array.Empty<ParticleSpriteFrame>();
        }

        var refs = new List<(int FileId, long PathId)>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is not IDictionary entryDict)
            {
                continue;
            }
            if (TryGetValue(entryDict, "sprite", out var ptrObj) && TryReadPPtr(ptrObj, out int fid, out long pid))
            {
                refs.Add((fid, pid));
            }
        }
        if (refs.Count == 0)
        {
            return Array.Empty<ParticleSpriteFrame>();
        }
        if (ownerFile == null)
        {
            var raw = new ParticleSpriteFrame[refs.Count];
            for (int i = 0; i < refs.Count; i++)
            {
                raw[i] = new ParticleSpriteFrame(refs[i].FileId, refs[i].PathId, new NumVec4(0f, 0f, 1f, 1f));
            }
            return raw;
        }
        var ptrs = new PPtr<AsObject>[refs.Count];
        for (int i = 0; i < refs.Count; i++)
        {
            ptrs[i] = new PPtr<AsObject>(refs[i].FileId, refs[i].PathId, ownerFile);
        }
        return ResolveUvSpritePPtrs(ptrs, ownerFile, textures, resolver);
    }

    private static IReadOnlyList<ParticleSpriteFrame> ResolveUvSpritePPtrs(
        PPtr<AsObject>[] spritePtrs,
        SerializedFile ownerFile,
        Dictionary<string, SKBitmap>? textures,
        ParticleAssetResolver? resolver)
    {
        var result = new List<ParticleSpriteFrame>(spritePtrs.Length);
        for (int i = 0; i < spritePtrs.Length; i++)
        {
            var ptr = spritePtrs[i];
            if (ptr == null || ptr.IsNull)
            {
                continue;
            }

            var uvRect = new NumVec4(0f, 0f, 1f, 1f);
            string? texKey = null;
            if (ResolvePPtr(ownerFile, ptr.m_FileID, ptr.m_PathID, resolver) is Sprite sprite && sprite.m_RD?.texture is { IsNull: false } texPtr)
            {
                if (ResolvePPtr(sprite.assetsFile ?? ownerFile, texPtr.m_FileID, texPtr.m_PathID, resolver) is Texture2D tex2d
                    && tex2d.m_Width > 0 && tex2d.m_Height > 0)
                {
                    var tr = sprite.m_RD.textureRect;
                    float w = tr.width > 0f ? tr.width : sprite.m_Rect.width;
                    float h = tr.height > 0f ? tr.height : sprite.m_Rect.height;
                    if (w > 0f && h > 0f)
                    {
                        float u0 = Math.Clamp(tr.x / tex2d.m_Width, 0f, 1f);
                        float vBottom = Math.Clamp(tr.y / tex2d.m_Height, 0f, 1f);
                        float u1 = Math.Clamp((tr.x + w) / tex2d.m_Width, 0f, 1f);
                        float vTop = Math.Clamp((tr.y + h) / tex2d.m_Height, 0f, 1f);
                        // Convert bottom-up Unity textureRect V to top-down decoded bitmap V.
                        uvRect = new NumVec4(u0, 1f - vTop, u1, 1f - vBottom);
                    }
                    if (textures != null)
                    {
                        texKey = $"{tex2d.assetsFile?.fileName ?? string.Empty}:{tex2d.m_PathID}:spr";
                        if (!textures.ContainsKey(texKey))
                        {
                            try
                            {
                                using var raw = tex2d.ConvertToImage(flip: true);
                                if (raw != null)
                                {
                                    textures[texKey] = NormalizeParticleTexture(raw, false, false);
                                }
                            }
                            catch
                            {
                                texKey = null;
                            }
                        }
                    }
                }
            }
            result.Add(new ParticleSpriteFrame(ptr.m_FileID, ptr.m_PathID, uvRect, texKey));
        }
        return result;
    }

    private static ParticleCollisionModule ParseCollisionModule(
        OrderedDictionary? colDict,
        SerializedFile? ownerFile,
        ParticleAssetResolver? resolver)
    {
        if (colDict == null)
        {
            return new ParticleCollisionModule();
        }

        bool enabled = ReadBool(colDict, "enabled", false);
        int type = ReadInt(colDict, "type", 0);
        int mode = ReadInt(colDict, "collisionMode", 0);
        var planePtrs = new List<PPtr<AsObject>>();
        if (ownerFile != null)
        {
            if (TryGetValue(colDict, "m_Planes", out var planesObj) && planesObj is IList planesList)
            {
                for (int i = 0; i < planesList.Count; i++)
                {
                    if (TryReadPPtr(planesList[i], out int fid, out long pid))
                    {
                        planePtrs.Add(new PPtr<AsObject>(fid, pid, ownerFile));
                    }
                }
            }
            else
            {
                for (int i = 0; i < 6; i++)
                {
                    if (TryGetValue(colDict, $"plane{i}", out var pObj) && TryReadPPtr(pObj, out int fid, out long pid))
                    {
                        planePtrs.Add(new PPtr<AsObject>(fid, pid, ownerFile));
                    }
                }
            }
        }

        var planes = ownerFile != null && planePtrs.Count > 0
            ? ResolveCollisionPlanes(planePtrs.ToArray(), ownerFile, resolver)
            : Array.Empty<ParticleCollisionPlane>();

        float maxKill = ReadFloat(colDict, "maxKillSpeed", float.PositiveInfinity);
        return new ParticleCollisionModule
        {
            Enabled = enabled,
            Type = type,
            Mode = mode,
            Dampen = ParseMinMaxCurveField(colDict, "m_Dampen", 0f),
            Bounce = ParseMinMaxCurveField(colDict, "m_Bounce", 1f),
            LifetimeLoss = ParseMinMaxCurveField(colDict, "m_EnergyLossOnCollision", 0f),
            MinKillSpeed = MathF.Max(0f, SanitizeFinite(ReadFloat(colDict, "minKillSpeed", 0f), 0f)),
            MaxKillSpeed = float.IsFinite(maxKill) && maxKill > 0f ? maxKill : float.PositiveInfinity,
            RadiusScale = MathF.Max(0f, SanitizeFinite(ReadFloat(colDict, "radiusScale", 1f), 1f)),
            SendCollisionMessages = ReadBool(colDict, "collisionMessages", false),
            CollidesWithDynamic = ReadBool(colDict, "collidesWithDynamic", true),
            InteriorCollisions = ReadBool(colDict, "interiorCollisions", false),
            Planes = planes
        };
    }

    private static IReadOnlyList<ParticleCollisionPlane> ResolveCollisionPlanes(
        PPtr<AsObject>[] planePtrs,
        SerializedFile ownerFile,
        ParticleAssetResolver? resolver)
    {
        var result = new List<ParticleCollisionPlane>(planePtrs.Length);
        for (int i = 0; i < planePtrs.Length; i++)
        {
            var ptr = planePtrs[i];
            if (ptr == null || ptr.IsNull) continue;
            if (ResolvePPtr(ownerFile, ptr.m_FileID, ptr.m_PathID, resolver) is Transform tr)
            {
                ExtractTransform(tr, out var pos, out var rot, out _);
                var normal = NumVec3.Transform(NumVec3.UnitY, rot);
                normal = normal.LengthSquared() > 1e-8f ? NumVec3.Normalize(normal) : NumVec3.UnitY;
                result.Add(new ParticleCollisionPlane(pos, normal, ptr.m_FileID, ptr.m_PathID));
            }
        }
        return result;
    }

    private static ParticleTriggerModule ParseTriggerModule(
        OrderedDictionary? trigDict,
        SerializedFile? ownerFile,
        ParticleAssetResolver? resolver)
    {
        if (trigDict == null)
        {
            return new ParticleTriggerModule();
        }

        bool enabled = ReadBool(trigDict, "enabled", false);
        int inside = ReadInt(trigDict, "inside", 0);
        int outside = ReadInt(trigDict, "outside", 0);
        int enter = ReadInt(trigDict, "enter", 0);
        int exit = ReadInt(trigDict, "exit", 0);
        float radiusScale = MathF.Max(0f, SanitizeFinite(ReadFloat(trigDict, "radiusScale", 1f), 1f));

        var colPtrs = new List<PPtr<AsObject>>();
        if (ownerFile != null)
        {
            if (TryGetValue(trigDict, "primitives", out var primObj) && primObj is IList primList)
            {
                for (int i = 0; i < primList.Count; i++)
                {
                    if (TryReadPPtr(primList[i], out int fid, out long pid))
                    {
                        colPtrs.Add(new PPtr<AsObject>(fid, pid, ownerFile));
                    }
                }
            }
            else
            {
                for (int i = 0; i < 6; i++)
                {
                    if (TryGetValue(trigDict, $"collisionShape{i}", out var cObj) && TryReadPPtr(cObj, out int fid, out long pid))
                    {
                        colPtrs.Add(new PPtr<AsObject>(fid, pid, ownerFile));
                    }
                }
            }
        }

        var volumes = ownerFile != null && colPtrs.Count > 0
            ? ResolveTriggerVolumes(colPtrs.ToArray(), ownerFile, resolver)
            : Array.Empty<ParticleTriggerVolume>();

        return new ParticleTriggerModule
        {
            Enabled = enabled,
            Inside = Enum.IsDefined(typeof(ParticleTriggerAction), inside) ? (ParticleTriggerAction)inside : ParticleTriggerAction.Ignore,
            Outside = Enum.IsDefined(typeof(ParticleTriggerAction), outside) ? (ParticleTriggerAction)outside : ParticleTriggerAction.Ignore,
            Enter = Enum.IsDefined(typeof(ParticleTriggerAction), enter) ? (ParticleTriggerAction)enter : ParticleTriggerAction.Ignore,
            Exit = Enum.IsDefined(typeof(ParticleTriggerAction), exit) ? (ParticleTriggerAction)exit : ParticleTriggerAction.Ignore,
            RadiusScale = radiusScale,
            Colliders = volumes
        };
    }

    private static IReadOnlyList<ParticleTriggerVolume> ResolveTriggerVolumes(
        PPtr<AsObject>[] colPtrs,
        SerializedFile ownerFile,
        ParticleAssetResolver? resolver)
    {
        var result = new List<ParticleTriggerVolume>(colPtrs.Length);
        for (int i = 0; i < colPtrs.Length; i++)
        {
            var ptr = colPtrs[i];
            if (ptr == null || ptr.IsNull) continue;
            var obj = ResolvePPtr(ownerFile, ptr.m_FileID, ptr.m_PathID, resolver);
            if (obj == null) continue;

            var center = NumVec3.Zero;
            var worldRot = NumQuat.Identity;
            var worldScale = NumVec3.One;
            var extents = new NumVec3(0.5f);
            bool isSphere = obj.type == ClassIDType.SphereCollider || obj.type == ClassIDType.CapsuleCollider;
            var ownerGo = TryResolveOwnerGameObject(obj, resolver);
            if (ownerGo != null && TryFindTransform(ownerGo, resolver, out var tr) && tr != null)
            {
                ExtractTransform(tr, out center, out worldRot, out worldScale);
                extents = new NumVec3(
                    MathF.Max(0.05f, MathF.Abs(worldScale.X) * 0.5f),
                    MathF.Max(0.05f, MathF.Abs(worldScale.Y) * 0.5f),
                    MathF.Max(0.05f, MathF.Abs(worldScale.Z) * 0.5f));
            }
            var fields = ReadFieldsWithFallback(obj, resolver);
            if (fields != null)
            {
                var localCenter = ReadVector3(fields, "m_Center", NumVec3.Zero);
                var scaledLocalCenter = localCenter * worldScale;
                center += NumVec3.Transform(scaledLocalCenter, worldRot);
                if (isSphere && HasKey(fields, "m_Radius"))
                {
                    float maxScale = MathF.Max(MathF.Abs(worldScale.X), MathF.Max(MathF.Abs(worldScale.Y), MathF.Abs(worldScale.Z)));
                    float r = MathF.Max(0.01f, SanitizeFinite(ReadFloat(fields, "m_Radius", 0.5f), 0.5f) * maxScale);
                    extents = new NumVec3(r, r, r);
                }
                else if (HasKey(fields, "m_Size"))
                {
                    var localHalf = ReadVector3(fields, "m_Size", NumVec3.One) * 0.5f * new NumVec3(MathF.Abs(worldScale.X), MathF.Abs(worldScale.Y), MathF.Abs(worldScale.Z));
                    extents = localHalf;
                }
            }
            result.Add(new ParticleTriggerVolume(center, extents, isSphere, ptr.m_FileID, ptr.m_PathID, worldRot));
        }
        return result;
    }

    private static ParticleLightsModule ParseLightsModule(OrderedDictionary? lightsDict)
    {
        if (lightsDict == null)
        {
            return new ParticleLightsModule();
        }
        int lightFid = 0; long lightPid = 0;
        TryReadPPtr(GetRaw(lightsDict, "light"), out lightFid, out lightPid);
        return new ParticleLightsModule
        {
            Enabled = ReadBool(lightsDict, "enabled", false),
            Ratio = Math.Clamp(SanitizeFinite(ReadFloat(lightsDict, "ratio", 0f), 0f), 0f, 1f),
            LightFileId = lightFid,
            LightPathId = lightPid,
            RandomDistribution = ReadBool(lightsDict, "randomDistribution", true),
            UseParticleColor = ReadBool(lightsDict, "color", true),
            SizeAffectsRange = ReadBool(lightsDict, "range", true),
            AlphaAffectsIntensity = ReadBool(lightsDict, "intensity", true),
            Range = ParseMinMaxCurveField(lightsDict, "rangeCurve", 1f),
            Intensity = ParseMinMaxCurveField(lightsDict, "intensityCurve", 1f),
            MaxLights = Math.Max(0, ReadInt(lightsDict, "maxLights", 20))
        };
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

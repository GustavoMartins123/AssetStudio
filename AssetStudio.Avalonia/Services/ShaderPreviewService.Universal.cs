using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    // Only keyword selection is shared. Render state and compatibility depend on each material.
    private static readonly ConditionalWeakTable<ShaderPreviewReader,
        ConditionalWeakTable<ShaderPreviewPassDefinition, ConcurrentDictionary<(string, string?), HashSet<string>>>> UniversalFirstChoices = new();

    internal const string CameraOpaqueTexture = "_CameraOpaqueTexture";
    internal const string CameraColorTexture = "_CameraColorTexture";
    internal const string CameraDepthTexture = "_CameraDepthTexture";

    internal static bool IsCameraDepthInput(string name) => name is CameraDepthTexture or "_DepthTexture" or "_CameraDepthAttachment";

    internal static bool IsCameraColorInput(string name, IReadOnlyDictionary<string, UnityTexEnv> textureSlots, ShaderPreviewReader reader) =>
        name is CameraOpaqueTexture or CameraColorTexture or "_GrabTexture" or "_ColorPyramidTexture"
        || (!textureSlots.ContainsKey(name) && !reader.TextureDefaults.ContainsKey(name)
            && (name.Contains("Opaque", StringComparison.OrdinalIgnoreCase) || name.Contains("Refraction", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PlaneReflection", StringComparison.OrdinalIgnoreCase)));

    private static readonly string[] UniversalColorModes = ["SRPDefaultUnlit", "Always", "UniversalForward", "UniversalForwardOnly"];

    private static readonly HashSet<string> SevereUnsupportedUniversalKeywordSet = new(StringComparer.Ordinal)
    {
        "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON",
        "STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON", "UNITY_SINGLE_PASS_STEREO",
        "DEBUG_DISPLAY", "EDITOR_VISUALIZATION"
    };

    internal static bool IsSevereUnsupportedUniversalKeyword(string keyword) =>
        SevereUnsupportedUniversalKeywordSet.Contains(keyword);

    internal static readonly HashSet<string> UnsupportedUniversalKeywordSet = new(StringComparer.Ordinal)
    {
        "INSTANCING_ON", "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON",
        "STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON", "UNITY_SINGLE_PASS_STEREO",
        "_FORWARD_PLUS", "_CLUSTER_LIGHT_LOOP", "_ADDITIONAL_LIGHTS_VERTEX",
        "PROBE_VOLUMES_L1", "PROBE_VOLUMES_L2",
        "_LIGHT_LAYERS", "_DBUFFER_MRT1", "_DBUFFER_MRT2", "_DBUFFER_MRT3",
        "_DECAL_LAYERS", "_SCREEN_SPACE_OCCLUSION",
        "_LIGHT_COOKIES", "_WRITE_RENDERING_LAYERS",
        "_SPOT", "_POINT",
        "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN",
        "_ADDITIONAL_LIGHT_SHADOWS", "_SHADOWS_SOFT", "_SHADOWS_SOFT_LOW", "_SHADOWS_SOFT_MEDIUM", "_SHADOWS_SOFT_HIGH",
        "LIGHTMAP_SHADOW_MIXING", "SHADOWS_SHADOWMASK", "USE_LEGACY_LIGHTMAPS",
        "DEBUG_DISPLAY", "EDITOR_VISUALIZATION",
        "FOG_LINEAR", "FOG_EXP", "FOG_EXP2", "LOD_FADE_CROSSFADE",
        "EVALUATE_SH_MIXED", "EVALUATE_SH_VERTEX", "_RENDER_PASS_ENABLED",
        "_CASTING_PUNCTUAL_LIGHT_SHADOW",
        "_GBUFFER_NORMALS_OCT",
        "REFLECTION_PROBE_ROTATION", "REFLECTION_PROBE_BLENDING", "REFLECTION_PROBE_BOX_PROJECTION",
        "_REFLECTION_PROBE_BLENDING", "_REFLECTION_PROBE_BOX_PROJECTION", "_REFLECTION_PROBE_ATLAS"
    };

    internal static bool HasUniversalSubShader(Shader shader)
    {
        try
        {
            return ShaderPreviewReader.SupportsVersion(shader.version)
                && ShaderPreviewSceneCache.Shared.GetOrAddReader(shader).SubShaders.Any(IsUniversal);
        }
        catch (Exception ex) when (ex is NotSupportedException or System.IO.InvalidDataException)
        {
            return false;
        }
    }

    internal static ShaderPreviewScene PrepareUniversal(Shader shader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, bool sceneCameraTextures, ShaderPreviewSceneCache? cache = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var reader = effectiveCache.GetOrAddReader(shader);
        if (reader is LegacyShaderPreview)
        {
            throw new NotSupportedException($"'{reader.Name}' is not a Scriptable Render Pipeline shader.");
        }

        var subShader = reader.SubShaders.FirstOrDefault(sub => IsUniversal(sub) && sub.Passes.Any(pass => pass.HasGraphicsProgram))
            ?? throw new NotSupportedException($"'{reader.Name}' has no D3D11 Universal Render Pipeline SubShader.");

        var values = new Dictionary<string, NumericsVector4>(reader.Values, StringComparer.Ordinal);
        var textureSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
        if (material != null)
        {
            foreach (var (name, value) in material.m_SavedProperties.m_Floats)
            {
                values[name] = new NumericsVector4(value, 0, 0, 0);
            }
            foreach (var (name, value) in material.m_SavedProperties.m_Ints)
            {
                values[name] = new NumericsVector4(value, 0, 0, 0);
            }
            foreach (var (name, value) in material.m_SavedProperties.m_Colors)
            {
                values[name] = new NumericsVector4(value.R, value.G, value.B, value.A);
            }
            foreach (var (name, slot) in material.m_SavedProperties.m_TexEnvs)
            {
                textureSlots[name] = slot;
            }
        }

        ConvertMaterialColorsToLinear(shader, values);

        foreach (string name in reader.TextureDefaults.Keys.Concat(textureSlots.Keys).Distinct(StringComparer.Ordinal))
        {
            values[name + "_ST"] = textureSlots.TryGetValue(name, out var slot)
                ? BuildTextureScaleOffset(slot)
                : new NumericsVector4(1, 1, 0, 0);
        }

        UrpRenderPipelineProvider.Instance.ConfigureInitialValues(reader, subShader, material, values);

        var materialKeywords = new HashSet<string>(material?.m_ValidKeywords ?? [], StringComparer.Ordinal);
        if (material == null)
        {
            materialKeywords.UnionWith(reader.DefaultKeywords);
        }
        UrpRenderPipelineProvider.InferStructuralSurfaceKeywords(reader, subShader, material, materialKeywords, values);

        var light = PreviewLights[0];
        var operations = new List<ShaderPreviewOperation>();
        var errors = new List<string>();
        bool primaryUniversalForwardFailed = false;
        foreach (var mode in UniversalColorModes)
        {
            foreach (var definition in subShader.Passes.Where(pass =>
                pass.Type == PassType.Normal && pass.HasGraphicsProgram && IsMode(pass, mode)
                && UrpRenderPipelineProvider.Instance.IsColorPass(reader, pass, subShader.Passes, BuiltInLightingPass.None, 1)
                && !IsShaderPassDisabled(material, pass.Name)
                && !IsShaderPassDisabled(material, pass.LightMode)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    operations.Add(new ShaderPreviewDraw(PrepareUniversalPassBestMatch(reader, subShader, definition, materialKeywords, values), light));
                }
                catch (Exception error) when (error is NotSupportedException or System.IO.InvalidDataException)
                {
                    errors.Add($"{definition.DisplayName}: {error.Message}");
                    if (IsPrimaryUniversalForwardMode(definition.LightMode))
                    {
                        primaryUniversalForwardFailed = true;
                    }
                }
            }
        }

        if (operations.Count == 0)
        {
            foreach (var definition in subShader.Passes.Where(pass =>
                pass.Type == PassType.Normal && pass.HasGraphicsProgram
                && UrpRenderPipelineProvider.Instance.IsColorPass(reader, pass, subShader.Passes, BuiltInLightingPass.None, 1)
                && !IsShaderPassDisabled(material, pass.Name)
                && !IsShaderPassDisabled(material, pass.LightMode)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    operations.Add(new ShaderPreviewDraw(PrepareUniversalPassBestMatch(reader, subShader, definition, materialKeywords, values), light));
                }
                catch (Exception error) when (error is NotSupportedException or System.IO.InvalidDataException)
                {
                    errors.Add($"{definition.DisplayName}: {error.Message}");
                }
            }
        }

        var draws = operations.OfType<ShaderPreviewDraw>().ToArray();
        if (draws.Length == 0
            || (primaryUniversalForwardFailed && errors.Count > 0 && draws.All(IsSecondarySrpDefaultUnlit)))
        {
            var classification = UrpRenderPipelineProvider.ClassifyMaterialPasses(subShader.Passes, material);
            if (classification.IsDeferredOnly && errors.Count > 0)
            {
                throw new NotSupportedException(
                    $"[{UrpDeferredPipelineCoordinator.DiagnosticDeferredPassRequired}] '{reader.Name}' exposes only a UniversalGBuffer pass and cannot silently fall back to UniversalForward. {string.Join(" ", errors)}");
            }
            throw new NotSupportedException(errors.Count == 0
                ? $"'{reader.Name}' has no Universal Render Pipeline color pass."
                : $"'{reader.Name}' has no usable Universal color pass. {string.Join(" ", errors)}");
        }

        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        var cameraTextures = new HashSet<string>(StringComparer.Ordinal);
        List<string>? fallbackNotes = null;
        foreach (var draw in operations.OfType<ShaderPreviewDraw>())
        {
            foreach (var binding in draw.Pass.Stages.SelectMany(stage => stage.Textures))
            {
                string name = draw.TextureSource(binding.Name);
                if (textures.ContainsKey(name) || cameraTextures.Contains(name))
                {
                    continue;
                }

                bool depthInput = IsCameraDepthInput(name);
                if ((depthInput || IsCameraColorInput(name, textureSlots, reader)) && binding.Dimension == ShaderPreviewTextureDimension.Texture2D)
                {
                    if (sceneCameraTextures)
                    {
                        cameraTextures.Add(name);
                        continue;
                    }

                    textures.Add(name, depthInput ? CreateFarDepthTexture(reversedZ: false) : CreateSolidTexture([46, 46, 46, 255], 1));
                    continue;
                }

                textures.Add(name, CreateUniversalTexture(name, binding.Dimension, material, textureSlots, reader, loadExternalSources, resolveAsset, effectiveCache, sceneCameraTextures, cancellationToken, ref fallbackNotes));
            }
        }

        var finalOperations = sceneCameraTextures
            ? operations
            : UrpRenderPipelineProvider.Instance.PostProcessOperations(
                reader,
                subShader,
                operations,
                PreviewLights,
                values,
                textures,
                RenderSize);
        bool animated = HasAnimatedOperations(finalOperations);
        var structuredBuffers = UrpRenderPipelineProvider.Instance.CreateStructuredBuffers(PreviewLights, RenderSize);
        return new ShaderPreviewScene(reader.Name, ShaderPreviewGeometry.Sphere, animated, finalOperations, PreviewAmbientLinear, PreviewLights,
            values, textures, Array.Empty<string>(), BuiltInLightingPass.None, null, cameraTextures)
        {
            SerializedShader = true,
            UniversalPipeline = true,
            LinearColorSpace = true,
            PipelineKind = RenderPipelineKind.Urp,
            StructuredBuffers = structuredBuffers.Count > 0 ? structuredBuffers : null,
            RenderQueue = ResolveRenderQueue(material, subShader),
            FallbackKind = fallbackNotes is { Count: > 0 }
                ? ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback
                : ShaderPreviewFallbackKind.NativeCompiled,
            FallbackNotes = fallbackNotes is { Count: > 0 }
                ? fallbackNotes.ToArray()
                : Array.Empty<string>()
        };
    }

    internal static (ShaderPreviewScene? Scene, UrpDeferredDiagnostic? Diagnostic) PrepareUniversalWithDeferredDiagnostics(
        Shader shader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        bool sceneCameraTextures,
        Scene3DUrpRendererSettings? urpSettings,
        bool deferredResolveAvailable,
        ShaderPreviewSceneCache? cache = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var reader = effectiveCache.GetOrAddReader(shader);
        if (reader is not LegacyShaderPreview)
        {
            var subShader = reader.SubShaders.FirstOrDefault(sub => IsUniversal(sub) && sub.Passes.Any(pass => pass.HasGraphicsProgram));
            if (subShader != null)
            {
                bool isTransparent = UrpRenderPipelineProvider.IsTransparentSurface(subShader, material, null, ResolveRenderQueue(material, subShader));
                var decision = UrpRenderPipelineProvider.RouteMaterialPass(
                    material?.m_Name ?? string.Empty,
                    reader.Name,
                    subShader.Passes,
                    urpSettings,
                    isTransparent,
                    material,
                    deferredResolveAvailable);
                if (decision.Route == UrpDeferredRouteKind.DeferredPassRequiredDiagnostic && decision.Diagnostic != null)
                {
                    return (null, decision.Diagnostic);
                }
            }
        }

        return (PrepareUniversal(shader, material, loadExternalSources, resolveAsset, cancellationToken, sceneCameraTextures, cache), null);
    }

    private static bool IsUniversal(ShaderPreviewSubShader subShader) =>
        subShader.Tags.TryGetValue("RenderPipeline", out string? pipeline) && pipeline.Contains("Universal", StringComparison.OrdinalIgnoreCase);

    internal static int ResolveRenderQueue(Material? material, ShaderPreviewSubShader subShader)
    {
        if (material != null && material.m_CustomRenderQueue >= 0)
        {
            return material.m_CustomRenderQueue;
        }

        if (!subShader.Tags.TryGetValue("Queue", out string? queue) || queue.Length == 0)
        {
            return 2000;
        }

        int offsetIndex = queue.IndexOfAny(['+', '-']);
        string baseName = offsetIndex >= 0 ? queue[..offsetIndex] : queue;
        int offset = offsetIndex >= 0 && int.TryParse(queue[offsetIndex..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        int baseQueue = baseName.Trim().ToLowerInvariant() switch
        {
            "background" => 1000,
            "geometry" => 2000,
            "alphatest" => 2450,
            "transparent" => 3000,
            "overlay" => 4000,
            var other => int.TryParse(other, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : 2000
        };
        return baseQueue + offset;
    }

    private readonly struct RankedPair(int score, int count, int pixelIndex, int vertexIndex)
    {
        public readonly int Score = score;
        public readonly int Count = count;
        public readonly int PixelIndex = pixelIndex;
        public readonly int VertexIndex = vertexIndex;
    }

    internal static LegacyShaderPreviewPass PrepareUniversalPassBestMatch(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlySet<string>? allowedRuntimeKeywords = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        var index = PassVariantIndex.GetOrCreate(reader, pass);
        if (index.VertexVariants.Length == 0 || index.PixelVariants.Length == 0)
        {
            throw new NotSupportedException($"Pass '{pass.DisplayName}' has no Direct3D 11 variants.");
        }

        var choices = UniversalFirstChoices.GetOrCreateValue(reader).GetOrCreateValue(pass);
        var key = BuildFilteredKeywordCacheKey(index, materialKeywords, allowedRuntimeKeywords);
        choices.TryGetValue(key, out var first);
        Exception? lastError = null;
        if (first != null && TryPrepare(first) is { } cached)
            return cached;

        // Fast O(V + P) path: find the globally optimal compatible (pixel, vertex) pair with zero
        // per-variant HashSet allocations and try it directly before ranking fallback pairs.
        if (first == null && TryFindBestUniversalPair(index, materialKeywords, allowedRuntimeKeywords, out var bestPair))
        {
            var bestSet = index.MaterializeUnion(bestPair.PixelIndex, bestPair.VertexIndex);
            if (choices.Count < 256)
                choices.TryAdd(key, bestSet);
            if (TryPrepare(bestSet) is { } preparedBest)
                return preparedBest;
            first = bestSet;
        }

        var rankedPairs = RankUniversalCandidatePairs(index, materialKeywords, allowedRuntimeKeywords);
        if (first == null && rankedPairs.Count > 0 && choices.Count < 256)
            choices.TryAdd(key, index.MaterializeUnion(rankedPairs[0].PixelIndex, rankedPairs[0].VertexIndex));

        int startIdx = first == null ? 0 : 1;
        for (int i = startIdx; i < rankedPairs.Count; i++)
        {
            var candidateSet = index.MaterializeUnion(rankedPairs[i].PixelIndex, rankedPairs[i].VertexIndex);
            if (TryPrepare(candidateSet) is { } prepared)
                return prepared;
        }

        throw new NotSupportedException(
            lastError != null
                ? $"Pass '{pass.DisplayName}' has no compatible Direct3D 11 Universal variant. {lastError.Message}"
                : $"Pass '{pass.DisplayName}' has no compatible Direct3D 11 Universal variant.",
            lastError);

        LegacyShaderPreviewPass? TryPrepare(IReadOnlySet<string> enabled)
        {
            try
            {
                var prepared = reader.PreparePass(subShader, pass, enabled, values);
                if (isPassCompatible == null || isPassCompatible(prepared))
                    return prepared;
            }
            catch (System.IO.InvalidDataException ex) when (ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                throw new NotSupportedException(
                    $"Pass '{pass.DisplayName}' cannot decode its Direct3D 11 program blob. {ex.Message}",
                    ex);
            }
            catch (Exception ex) when (ex is NotSupportedException or System.IO.InvalidDataException)
            {
                lastError = ex;
            }
            return null;
        }
    }

    internal static IReadOnlySet<string> ChooseUniversalKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords = null)
    {
        var index = PassVariantIndex.GetOrCreate(reader, pass);
        if (index.VertexVariants.Length == 0 || index.PixelVariants.Length == 0)
        {
            throw new NotSupportedException($"Pass '{pass.DisplayName}' has no Direct3D 11 variants.");
        }

        if (TryFindBestUniversalPair(index, materialKeywords, allowedRuntimeKeywords, out var bestPair))
        {
            return index.MaterializeUnion(bestPair.PixelIndex, bestPair.VertexIndex);
        }

        throw new NotSupportedException($"Pass '{pass.DisplayName}' has no matching Direct3D 11 vertex and pixel variant pair.");
    }

    private static (string, string?) BuildFilteredKeywordCacheKey(
        PassVariantIndex index,
        IReadOnlySet<string> materialKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords)
    {
        string matKey = BuildFilteredSetKey(index, materialKeywords);
        string? allowedKey = allowedRuntimeKeywords == null ? null : BuildFilteredSetKey(index, allowedRuntimeKeywords);
        return (matKey, allowedKey);
    }

    private static string BuildFilteredSetKey(PassVariantIndex index, IReadOnlySet<string> set)
    {
        if (set.Count == 0) return string.Empty;
        List<string>? relevant = null;
        foreach (string kw in set)
        {
            if (index.KeywordToId.ContainsKey(kw))
            {
                (relevant ??= new List<string>(4)).Add(kw);
            }
        }
        if (relevant == null || relevant.Count == 0) return string.Empty;
        if (relevant.Count == 1) return relevant[0];
        relevant.Sort(StringComparer.Ordinal);
        return string.Join('\0', relevant);
    }

    private static void BuildUniversalScoringTables(
        PassVariantIndex index,
        IReadOnlySet<string> materialKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords,
        Span<bool> isWantedVertex,
        Span<bool> isWantedPixel,
        Span<int> missingPenalty,
        Span<int> extraPenalty,
        out int baseVertexMissing,
        out int basePixelMissing)
    {
        int k = index.Keywords.Length;
        Span<bool> isAllowed = k <= 256 ? stackalloc bool[k] : new bool[k];
        if (allowedRuntimeKeywords != null)
        {
            foreach (string kw in allowedRuntimeKeywords)
            {
                if (index.KeywordToId.TryGetValue(kw, out int id))
                {
                    isAllowed[id] = true;
                }
            }
        }

        for (int id = 0; id < k; id++)
        {
            bool allowed = isAllowed[id];
            missingPenalty[id] = index.IsStructural[id] ? 10000 : (allowed ? 60 : 100);

            if (index.IsSevereUniversal[id])
            {
                extraPenalty[id] = 50000;
            }
            else if (index.IsSoftInstancingOrProbe[id])
            {
                extraPenalty[id] = allowed ? 2 : 750;
            }
            else if (index.IsLightmap[id])
            {
                extraPenalty[id] = allowed ? 2 : 500;
            }
            else if (index.IsStructural[id])
            {
                extraPenalty[id] = 200;
            }
            else if (allowed)
            {
                extraPenalty[id] = 2;
            }
            else if (index.IsUnsupportedUniversal[id] || index.IsEmulatedRuntime[id])
            {
                extraPenalty[id] = 20;
            }
            else
            {
                extraPenalty[id] = 1;
            }
        }

        baseVertexMissing = 0;
        basePixelMissing = 0;
        foreach (string kw in materialKeywords)
        {
            if (!index.KeywordToId.TryGetValue(kw, out int id))
            {
                continue;
            }
            if (index.IsDisfavoredUniversal[id] && !isAllowed[id])
            {
                continue;
            }
            if (index.InVertex[id] && !isWantedVertex[id])
            {
                isWantedVertex[id] = true;
                baseVertexMissing += missingPenalty[id];
            }
            if (index.InPixel[id] && !isWantedPixel[id])
            {
                isWantedPixel[id] = true;
                basePixelMissing += missingPenalty[id];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ScoreIndexedUniversalVariant(
        int[] kwIds,
        int baseMissing,
        ReadOnlySpan<bool> isWanted,
        ReadOnlySpan<int> missingPenalty,
        ReadOnlySpan<int> extraPenalty)
    {
        int score = baseMissing;
        for (int i = 0; i < kwIds.Length; i++)
        {
            int id = kwIds[i];
            if (isWanted[id])
            {
                score -= missingPenalty[id];
            }
            else
            {
                score += extraPenalty[id];
            }
        }
        return score;
    }

    private static bool TryFindBestUniversalPair(
        PassVariantIndex index,
        IReadOnlySet<string> materialKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords,
        out RankedPair bestPair)
    {
        int k = index.Keywords.Length;
        Span<bool> isWantedVertex = k <= 256 ? stackalloc bool[k] : new bool[k];
        Span<bool> isWantedPixel = k <= 256 ? stackalloc bool[k] : new bool[k];
        Span<int> missingPenalty = k <= 256 ? stackalloc int[k] : new int[k];
        Span<int> extraPenalty = k <= 256 ? stackalloc int[k] : new int[k];
        BuildUniversalScoringTables(
            index, materialKeywords, allowedRuntimeKeywords,
            isWantedVertex, isWantedPixel, missingPenalty, extraPenalty,
            out int baseVertexMissing, out int basePixelMissing);

        int bucketCount = index.BucketCount;
        var bestVertexIdx = new int[bucketCount];
        var bestVertexScore = new int[bucketCount];
        var bestVertexLen = new int[bucketCount];
        Array.Fill(bestVertexIdx, -1);

        var vertexVariants = index.VertexVariants;
        for (int v = 0; v < vertexVariants.Length; v++)
        {
            var variant = vertexVariants[v];
            int b = variant.SharedBucketId;
            int vScore = ScoreIndexedUniversalVariant(variant.KeywordIds, baseVertexMissing, isWantedVertex, missingPenalty, extraPenalty);
            int vLen = variant.KeywordIds.Length;
            if (bestVertexIdx[b] < 0
                || vScore < bestVertexScore[b]
                || (vScore == bestVertexScore[b] && vLen < bestVertexLen[b]))
            {
                bestVertexIdx[b] = v;
                bestVertexScore[b] = vScore;
                bestVertexLen[b] = vLen;
            }
        }

        bool found = false;
        int globalBestScore = int.MaxValue;
        int globalBestCount = int.MaxValue;
        int globalBestP = -1;
        int globalBestV = -1;

        var pixelVariants = index.PixelVariants;
        var bucketSharedCounts = index.BucketSharedCounts;
        for (int p = 0; p < pixelVariants.Length; p++)
        {
            var variant = pixelVariants[p];
            int b = variant.SharedBucketId;
            if ((uint)b >= (uint)bucketCount)
            {
                continue;
            }
            int v = bestVertexIdx[b];
            if (v < 0)
            {
                continue;
            }

            int pScore = ScoreIndexedUniversalVariant(variant.KeywordIds, basePixelMissing, isWantedPixel, missingPenalty, extraPenalty);
            int pairScore = pScore + bestVertexScore[b];
            int pairCount = variant.KeywordIds.Length + bestVertexLen[b] - bucketSharedCounts[b];
            if (!found
                || pairScore < globalBestScore
                || (pairScore == globalBestScore && pairCount < globalBestCount))
            {
                found = true;
                globalBestScore = pairScore;
                globalBestCount = pairCount;
                globalBestP = p;
                globalBestV = v;
            }
        }

        bestPair = found ? new RankedPair(globalBestScore, globalBestCount, globalBestP, globalBestV) : default;
        return found;
    }

    private static List<RankedPair> RankUniversalCandidatePairs(
        PassVariantIndex index,
        IReadOnlySet<string> materialKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords)
    {
        int k = index.Keywords.Length;
        Span<bool> isWantedVertex = k <= 256 ? stackalloc bool[k] : new bool[k];
        Span<bool> isWantedPixel = k <= 256 ? stackalloc bool[k] : new bool[k];
        Span<int> missingPenalty = k <= 256 ? stackalloc int[k] : new int[k];
        Span<int> extraPenalty = k <= 256 ? stackalloc int[k] : new int[k];
        BuildUniversalScoringTables(
            index, materialKeywords, allowedRuntimeKeywords,
            isWantedVertex, isWantedPixel, missingPenalty, extraPenalty,
            out int baseVertexMissing, out int basePixelMissing);

        const int maxVertexMatchesPerPixel = 4;
        int bucketCount = index.BucketCount;
        var vertexVariants = index.VertexVariants;
        var topVertexIdx = new int[bucketCount * maxVertexMatchesPerPixel];
        var topVertexScore = new int[bucketCount * maxVertexMatchesPerPixel];
        var topVertexLen = new int[bucketCount * maxVertexMatchesPerPixel];
        var topVertexCount = new int[bucketCount];

        for (int v = 0; v < vertexVariants.Length; v++)
        {
            var variant = vertexVariants[v];
            int b = variant.SharedBucketId;
            int vScore = ScoreIndexedUniversalVariant(variant.KeywordIds, baseVertexMissing, isWantedVertex, missingPenalty, extraPenalty);
            int vLen = variant.KeywordIds.Length;

            int baseSlot = b * maxVertexMatchesPerPixel;
            int curCount = topVertexCount[b];
            int insertPos = curCount;
            while (insertPos > 0)
            {
                int prevSlot = baseSlot + insertPos - 1;
                int prevScore = topVertexScore[prevSlot];
                if (vScore > prevScore || (vScore == prevScore && vLen >= topVertexLen[prevSlot]))
                {
                    break;
                }
                if (insertPos < maxVertexMatchesPerPixel)
                {
                    topVertexIdx[baseSlot + insertPos] = topVertexIdx[prevSlot];
                    topVertexScore[baseSlot + insertPos] = prevScore;
                    topVertexLen[baseSlot + insertPos] = topVertexLen[prevSlot];
                }
                insertPos--;
            }
            if (insertPos < maxVertexMatchesPerPixel)
            {
                topVertexIdx[baseSlot + insertPos] = v;
                topVertexScore[baseSlot + insertPos] = vScore;
                topVertexLen[baseSlot + insertPos] = vLen;
                if (curCount < maxVertexMatchesPerPixel)
                {
                    topVertexCount[b] = curCount + 1;
                }
            }
        }

        var pixelVariants = index.PixelVariants;
        var bucketSharedCounts = index.BucketSharedCounts;
        var pairs = new List<RankedPair>(Math.Min(pixelVariants.Length * 2, 4096));

        for (int p = 0; p < pixelVariants.Length; p++)
        {
            var variant = pixelVariants[p];
            int b = variant.SharedBucketId;
            if ((uint)b >= (uint)bucketCount)
            {
                continue;
            }
            int vCount = topVertexCount[b];
            if (vCount == 0)
            {
                continue;
            }

            int pScore = ScoreIndexedUniversalVariant(variant.KeywordIds, basePixelMissing, isWantedPixel, missingPenalty, extraPenalty);
            int pLen = variant.KeywordIds.Length;
            int sharedLen = bucketSharedCounts[b];
            int baseSlot = b * maxVertexMatchesPerPixel;
            for (int j = 0; j < vCount; j++)
            {
                int slot = baseSlot + j;
                pairs.Add(new RankedPair(
                    pScore + topVertexScore[slot],
                    pLen + topVertexLen[slot] - sharedLen,
                    p,
                    topVertexIdx[slot]));
            }
        }

        pairs.Sort(static (a, b) =>
        {
            int cmp = a.Score.CompareTo(b.Score);
            return cmp != 0 ? cmp : a.Count.CompareTo(b.Count);
        });
        return pairs;
    }

    private static bool IsDisfavoredUniversalKeyword(string keyword) =>
        UnsupportedUniversalKeywordSet.Contains(keyword)
        || RenderPipelineKeywordMatcher.IsDisfavoredRuntimeKeyword(keyword);

    internal static int ScoreUniversalVariant(
        IReadOnlySet<string> keywords,
        IReadOnlySet<string> wanted,
        IReadOnlySet<string>? allowedRuntimeKeywords = null)
    {
        int score = 0;
        foreach (string kw in wanted)
        {
            if (!keywords.Contains(kw))
            {
                // Structural surface keywords (_ALPHATEST_ON, _SURFACE_TYPE_TRANSPARENT, etc.) must NEVER
                // be dropped to avoid safely-emulated runtime keywords (FOG_*, shadows, Forward+, etc.).
                bool isAllowedRuntime = allowedRuntimeKeywords != null && allowedRuntimeKeywords.Contains(kw);
                score += RenderPipelineKeywordMatcher.StructuralSurfaceKeywords.Contains(kw)
                    ? 10000
                    : (isAllowedRuntime ? 60 : 100);
            }
        }

        foreach (string keyword in keywords)
        {
            if (wanted.Contains(keyword))
            {
                continue;
            }

            bool isAllowedRuntime = allowedRuntimeKeywords != null && allowedRuntimeKeywords.Contains(keyword);
            if (SevereUnsupportedUniversalKeywordSet.Contains(keyword) ||
                RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains(keyword))
            {
                score += 50000;
            }
            else if (RenderPipelineKeywordMatcher.SoftInstancingOrProbeKeywords.Contains(keyword))
            {
                score += isAllowedRuntime ? 2 : 750;
            }
            else if (RenderPipelineKeywordMatcher.LightmapKeywords.Contains(keyword))
            {
                score += isAllowedRuntime ? 2 : 500;
            }
            else if (RenderPipelineKeywordMatcher.StructuralSurfaceKeywords.Contains(keyword))
            {
                score += 200;
            }
            else if (isAllowedRuntime)
            {
                score += 2;
            }
            else if (UnsupportedUniversalKeywordSet.Contains(keyword) ||
                     RenderPipelineKeywordMatcher.EmulatedRuntimeKeywords.Contains(keyword))
            {
                score += 20;
            }
            else
            {
                score += 1;
            }
        }

        return score;
    }

    private static ShaderPreviewTexture CreateUniversalTexture(string name, ShaderPreviewTextureDimension dimension, Material? material,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots, ShaderPreviewReader reader,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache, bool reversedZ, CancellationToken cancellationToken,
        ref List<string>? fallbackNotes)
    {
        if (material != null && textureSlots.TryGetValue(name, out var slot) && !slot.m_Texture.IsNull)
        {
            if (IsRuntimeRenderTextureReference(slot.m_Texture, material.assetsFile, loadExternalSources, cancellationToken))
            {
                // Runtime RenderTexture slots have no baked pixels on disk. In Unity, an unrendered
                // 2D RenderTexture starts cleared to black rather than full-white; returning a black
                // opaque 2D fallback prevents high-gain emissive/display shaders from blowing out.
                fallbackNotes ??= new List<string>(2);
                var note = $"Substituted neutral fallback texture for runtime RenderTexture slot '{name}'";
                if (!fallbackNotes.Contains(note, StringComparer.Ordinal))
                {
                    fallbackNotes.Add(note);
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D)
                {
                    return CreateSolidTexture([0, 0, 0, 255], 1);
                }
            }
            else
            {
                try
                {
                    var asset = ResolveReference(slot.m_Texture, material.assetsFile, loadExternalSources, resolveAsset, cancellationToken);
                    return ReadTexture(asset, dimension, linearColorSpace: true, cache: cache);
                }
                catch (Exception ex) when (ex is NotSupportedException or System.IO.InvalidDataException)
                {
                    Logger.Warning($"Material texture '{name}' could not be read for the shader view: {ex.Message}");
                    fallbackNotes ??= new List<string>(2);
                    var note = $"Texture slot '{name}' could not be decoded; bound fallback default";
                    if (!fallbackNotes.Contains(note, StringComparer.Ordinal))
                    {
                        fallbackNotes.Add(note);
                    }
                }
            }
        }

        if (reader.TextureDefaults.TryGetValue(name, out string? declared))
        {
            return CreateDeclaredTexture(name, declared, dimension, linearColorSpace: true, UrpRenderPipelineProvider.Instance, reversedZ);
        }

        if (UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(name, dimension, PreviewAmbientLinear, reversedZ) is { } providerTexture)
        {
            return providerTexture;
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2D)
        {
            if (name.Contains("Shadowmap", StringComparison.OrdinalIgnoreCase))
            {
                return CreateFarDepthTexture(reversedZ) with { Comparison = true };
            }
        }

        return dimension switch
        {
            ShaderPreviewTextureDimension.Cube => CreateReflectionProbe(PreviewAmbientLinear, srgb: true),
            ShaderPreviewTextureDimension.Texture3D => new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 255, 255, 255], 1, 1, 1, 0,
                VolumeDepth: 1, Dimension: ShaderPreviewTextureDimension.Texture3D),
            ShaderPreviewTextureDimension.Texture2DArray => new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 255, 255, 255, 255, 255, 255, 255], 1, 1, 1, 0,
                ArraySize: 2, Dimension: ShaderPreviewTextureDimension.Texture2DArray),
            _ => CreateSolidTexture(ResolveNeutralUniversalFallbackColor(name), 1)
        };
    }

    internal static byte[] ResolveNeutralUniversalFallbackColor(string texturePropertyName)
    {
        if (string.IsNullOrWhiteSpace(texturePropertyName))
        {
            return [255, 255, 255, 255];
        }

        if (texturePropertyName.Contains("Normal", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("Bump", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("_Nrm", StringComparison.OrdinalIgnoreCase))
        {
            return [128, 128, 255, 255];
        }

        if (texturePropertyName.Contains("Emission", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("Emissive", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("GlowMap", StringComparison.OrdinalIgnoreCase)
            || texturePropertyName.Contains("GlowTex", StringComparison.OrdinalIgnoreCase))
        {
            return [0, 0, 0, 255];
        }

        return [255, 255, 255, 255];
    }

    private static ShaderPreviewTexture CreateFarDepthTexture(bool reversedZ = true) =>
        new(1, 1, 1, PreviewTextureFormat.R32Float, 4, false, BitConverter.GetBytes(reversedZ ? 0f : 1f), 0, 1, 1, 0);

    private static NumericsMatrix4x4 ResolveUniversalMatrix(string name, int arraySize, NumericsMatrix4x4 view, NumericsMatrix4x4 projection)
    {
        if (arraySize != 1)
        {
            return default;
        }

        var viewProjection = view * projection;
        return name switch
        {
            "unity_MatrixV" or "glstate_matrix_modelview0" or "_ViewMatrix" => view,
            "unity_WorldToCamera" => view * NumericsMatrix4x4.CreateScale(1f, 1f, -1f),
            "unity_MatrixInvV" or "_InvViewMatrix" => Inverse(view),
            "unity_CameraToWorld" => NumericsMatrix4x4.CreateScale(1f, 1f, -1f) * Inverse(view),
            "unity_MatrixP" or "glstate_matrix_projection" or "unity_CameraProjection" or "_ProjMatrix" => projection,
            "unity_MatrixInvP" or "unity_CameraInvProjection" or "_InvProjMatrix" => Inverse(projection),
            "unity_MatrixVP" or "glstate_matrix_mvp" or "unity_MatrixMVP" or "_ViewProjMatrix" or "_NonJitteredViewProjMatrix" or "_PrevViewProjMatrix" => viewProjection,
            "unity_MatrixInvVP" or "_InvViewProjMatrix" => Inverse(viewProjection),
            _ => NumericsMatrix4x4.Identity
        };
    }

    private static NumericsVector4? ResolveUniversalVector(string name, ShaderPreviewScene scene, ShaderPreviewDraw draw,
        ShaderPreviewLight light, NumericsMatrix4x4 view, int width, int height, float time)
    {
        int safeWidth = Math.Max(1, width);
        int safeHeight = Math.Max(1, draw.Output?.Height ?? height);
        int additionalCount = Math.Max(0, scene.Lights.Count - 1);
        return name switch
        {
            "_MainLightPosition" => new NumericsVector4(light.Direction, 0),
            "_MainLightColor" => new NumericsVector4(light.Color, 1),
            "_MainLightOcclusionProbes" or "_MainLightOcclusionProbesChannel" => UrpRenderPipelineProvider.DefaultOcclusionProbeChannel,
            "_ShadowBias" => new NumericsVector4(-0.005f, -0.05f, 0f, 0f),
            "_LightDirection" or "_LightPosition" => new NumericsVector4(light.Direction, 0f),
            "_MainLightShadowParams" => NumericsVector4.Zero,
            "_AmbientOcclusionParam" => NumericsVector4.Zero,
            "_FPParams0" => additionalCount > 0 ? new NumericsVector4(0f, 0f, 0f, additionalCount) : NumericsVector4.Zero,
            "_FPParams1" => additionalCount > 0 ? new NumericsVector4(0f, 0f, 1f, 0f) : NumericsVector4.Zero,
            "_FPParams2" => additionalCount > 0 ? new NumericsVector4(1f, 1f, 0f, 0f) : NumericsVector4.Zero,
            "unity_LightData" => new NumericsVector4(0, additionalCount, 1, 0),
            "_AdditionalLightsCount" => new NumericsVector4(additionalCount, 0, 0, 0),
            "_GlossyEnvironmentColor" or "glossyEnvironmentColor" => new NumericsVector4(scene.AmbientLinear, 1),
            "_GlossyEnvironmentCubeMap_HDR" or "unity_SpecCube0_HDR" or "unity_SpecCube1_HDR"
                or "unity_Lightmap_HDR" or "unity_DynamicLightmap_HDR" => new NumericsVector4(1, 1, 0, 0),
            "unity_SpecCube0_Rotation" or "unity_SpecCube0_ProbeRotation" or "unity_SpecCube1_Rotation" or "unity_SpecCube1_ProbeRotation" or "urp_ReflProbes_Rotation" => NumericsVector4.UnitW,
            "urp_ReflProbes_Count" => NumericsVector4.Zero,
            "_EnableProbeVolumes" => NumericsVector4.Zero,
            "_PoolDim_CellInMeters" or "_IndicesDim_IndexChunkSize" => NumericsVector4.One,
            "_Biases_CellInMinBrick_MinBrickSize" => new NumericsVector4(0f, 0f, 1f, 1f),
            "_Weight_MinLoadedCell" => new NumericsVector4(0f, 1f, 1f, 1f),
            "_MinCellPos_Noise" or "_LeakReductionParams" or "_MaxLoadedCell_FrameIndex" or "_SkyOcclusionParams" => NumericsVector4.Zero,
            "_NormalizationClamp_Padding12" => new NumericsVector4(1f, 0f, 0f, 0f),
            "_TimeParameters" => new NumericsVector4(time, MathF.Sin(time), MathF.Cos(time), 0),
            "_ScaledScreenParams" => new NumericsVector4(safeWidth, safeHeight, 1f + 1f / safeWidth, 1f + 1f / safeHeight),
            "_ScreenSize" => new NumericsVector4(safeWidth, safeHeight, 1f / safeWidth, 1f / safeHeight),
            "_ScreenCoordScaleBias" or "_ScaleBiasRt" or "_ScaleBias" => new NumericsVector4(1f, 1f, 0f, 0f),
            "_CameraDirection" => new NumericsVector4(-view.M13, -view.M23, -view.M33, 0f),
            "_RTHandleScale" => NumericsVector4.One,
            "unity_FogParams" => new NumericsVector4(0f, 0f, 0f, 1f),
            "unity_ColorSpaceDielectricSpec" => new NumericsVector4(0.04f, 0.04f, 0.04f, 0.96f),
            "unity_ColorSpaceDouble" => new NumericsVector4(4.5947938f, 4.5947938f, 4.5947938f, 2.0f),
            "unity_ColorSpaceGrey" => new NumericsVector4(0.214041144f, 0.214041144f, 0.214041144f, 0.5f),
            "unity_ColorSpaceLuminance" => new NumericsVector4(0.2126729f, 0.7151522f, 0.0721750f, 0f),
            "unity_AmbientSky" => new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientSky(scene.AmbientLinear), 1f),
            "unity_AmbientEquator" => new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientEquator(scene.AmbientLinear), 1f),
            "unity_AmbientGround" => new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientGround(scene.AmbientLinear), 1f),
            "glstate_lightmodel_ambient" or "UNITY_LIGHTMODEL_AMBIENT" => new NumericsVector4(scene.AmbientLinear, 1f),
            "unity_SHAr" => UrpRenderPipelineProvider.ComputeHemisphereSh(scene.AmbientLinear, light).ShAr,
            "unity_SHAg" => UrpRenderPipelineProvider.ComputeHemisphereSh(scene.AmbientLinear, light).ShAg,
            "unity_SHAb" => UrpRenderPipelineProvider.ComputeHemisphereSh(scene.AmbientLinear, light).ShAb,
            "unity_RenderingLayer" => new NumericsVector4(
                UrpRenderPipelineProvider.AllRenderingLayerBitsFloat,
                0f,
                0f,
                0f),
            "_MainLightLayerMask" or "_DecalLayerMaskFromDecal" => new NumericsVector4(UrpRenderPipelineProvider.AllLightLayerMaskFloat, 0, 0, 0),
            "unity_WorldTransformParams" => new NumericsVector4(0f, 0f, 0f, UrpRenderPipelineProvider.ComputeWorldTransformSign(draw.Matrices)),
            "_ProjectionParams" => new NumericsVector4(-1f, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, 1f / ShaderPreviewCamera.Far),
            "_ZBufferParams" => DepthParameters(ShaderPreviewCamera.Near, ShaderPreviewCamera.Far),
            _ => null
        };
    }

    internal static NumericsVector4 DepthParameters(float near, float far)
    {
        float x = 1f - far / near;
        float y = far / near;
        return new NumericsVector4(x, y, x / far, y / far);
    }
}

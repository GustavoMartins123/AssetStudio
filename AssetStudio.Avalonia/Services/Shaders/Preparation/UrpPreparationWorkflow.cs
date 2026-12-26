using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Reflection;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Standalone Universal Render Pipeline preview preparation workflow delegating to the
/// shared property resolution, pass filtering, unified variant matcher, and texture decoders.
/// </summary>
internal static class UrpPreparationWorkflow
{
    internal static bool HasUniversalSubShader(Shader shader)
    {
        try
        {
            return ShaderPreviewReader.SupportsVersion(shader.version)
                && ShaderPreviewSceneCache.Shared.GetOrAddReader(shader).SubShaders.Any(IsUniversal);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            return false;
        }
    }

    internal static ShaderPreviewScene PrepareUniversal(
        Shader shader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        bool sceneCameraTextures,
        ShaderPreviewSceneCache? cache = null,
        bool? projectLinearColorSpace = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        bool isLinear = projectLinearColorSpace ?? true;
        var reader = effectiveCache.GetOrAddReader(shader);
        if (reader is LegacyShaderPreview)
        {
            throw new NotSupportedException($"'{reader.Name}' is not a Scriptable Render Pipeline shader.");
        }

        var subShader = reader.SubShaders.FirstOrDefault(sub => IsUniversal(sub) && sub.Passes.Any(pass => pass.HasGraphicsProgram))
            ?? throw new NotSupportedException($"'{reader.Name}' has no D3D11 Universal Render Pipeline SubShader.");

        var values = new Dictionary<string, NumericsVector4>(reader.Values, StringComparer.Ordinal);
        var intValues = new Dictionary<string, int>(StringComparer.Ordinal);
        var textureSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
        PropertyResolutionStage.ApplyMaterialSavedProperties(material, values, textureSlots, intValues);
        if (isLinear)
        {
            PropertyResolutionStage.ConvertMaterialColorsToLinear(shader, values);
        }
        PropertyResolutionStage.PopulateTextureTransforms(reader.Name, serialized: true, reader.TextureDefaults.Keys, textureSlots, values);

        UrpRenderPipelineProvider.Instance.ConfigureInitialValues(reader, subShader, material, values);

        var materialKeywords = new HashSet<string>(material?.m_ValidKeywords ?? [], StringComparer.Ordinal);
        if (material?.m_InvalidKeywords is { Length: > 0 } invalidKeywords)
        {
            materialKeywords.ExceptWith(invalidKeywords);
        }
        if (material == null)
        {
            materialKeywords.UnionWith(reader.DefaultKeywords);
        }
        if (isLinear)
        {
            materialKeywords.Remove("UNITY_COLORSPACE_GAMMA");
        }
        else
        {
            materialKeywords.Add("UNITY_COLORSPACE_GAMMA");
        }
        bool isLwrp = LwrpPipelineRules.IsLwrpSubShader(subShader, reader.Name);
        if (isLwrp)
        {
            materialKeywords.Remove("_FORWARD_PLUS");
            materialKeywords.Remove("_CLUSTER_LIGHT_LOOP");
            materialKeywords.Remove("_DBUFFER_MRT1");
            materialKeywords.Remove("_DBUFFER_MRT2");
            materialKeywords.Remove("_DBUFFER_MRT3");
            materialKeywords.Remove("_DECAL_LAYERS");
            materialKeywords.Remove("_WRITE_RENDERING_LAYERS");
            materialKeywords.Remove("_GBUFFER_NORMALS_OCT");
            materialKeywords.Remove("_LIGHT_LAYERS");
        }
        UrpRenderPipelineProvider.InferStructuralSurfaceKeywords(reader, subShader, material, materialKeywords, values, shader);
        if (material?.m_InvalidKeywords is { Length: > 0 } finalInvalidKeywords)
        {
            materialKeywords.ExceptWith(finalInvalidKeywords);
        }

        var light = ShaderIdentificationStage.DefaultPreviewLights[0];
        var operations = new List<ShaderPreviewOperation>();
        var errors = new List<string>();
        var diagnostics = new ShaderPreparationDiagnostics();
        bool primaryUniversalForwardFailed = false;

        foreach (var mode in UrpPipelineRules.UniversalColorModes)
        {
            foreach (var definition in subShader.Passes.Where(pass =>
                pass.Type == PassType.Normal && pass.HasGraphicsProgram && ShaderPassFilter.IsMode(pass, mode)
                && UrpRenderPipelineProvider.Instance.IsColorPass(reader, pass, subShader.Passes, BuiltInLightingPass.None, 1)
                && !ShaderPassFilter.IsShaderPassDisabled(material, pass.Name)
                && !ShaderPassFilter.IsShaderPassDisabled(material, pass.LightMode)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var preparedPass = VariantPairMatcher.PrepareUniversalPassBestMatch(reader, subShader, definition, materialKeywords, values);
                    operations.Add(new ShaderPreviewDraw(preparedPass, light));
                    RecordUrpVariantReport(diagnostics, reader, subShader, definition, preparedPass, materialKeywords);
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException)
                {
                    string message = $"{definition.DisplayName}: {error.Message}";
                    errors.Add(message);
                    var incomp = new ShaderVariantIncompatibility(
                        ShaderResourceIncompatibilityKind.MissingShaderVariant,
                        definition.DisplayName,
                        Stage: "Graphics",
                        Detail: error.Message);
                    diagnostics.RecordIncompatibility(incomp);
                    diagnostics.RecordDiagnostic("UrpColorPassFailed", "UrpPreparation", message, ShaderPreparationDiagnosticSeverity.Warning, definition.DisplayName);
                    diagnostics.RecordVariantReport(CompatibilityAndFallbackStage.BuildVariantDiagnosticReport(
                        reader, subShader, definition, compiledPass: null, ShaderExecutionMode.UnsupportedFallback,
                        CompatibilityAndFallbackStage.ResolveTargetBackendLabel(reader.Platform),
                        materialKeywords, [incomp], [message]));
                    if (ShaderPassFilter.IsPrimaryUniversalForwardMode(definition.LightMode))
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
                && !ShaderPassFilter.IsShaderPassDisabled(material, pass.Name)
                && !ShaderPassFilter.IsShaderPassDisabled(material, pass.LightMode)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var preparedPass = VariantPairMatcher.PrepareUniversalPassBestMatch(reader, subShader, definition, materialKeywords, values);
                    operations.Add(new ShaderPreviewDraw(preparedPass, light));
                    RecordUrpVariantReport(diagnostics, reader, subShader, definition, preparedPass, materialKeywords);
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException)
                {
                    string message = $"{definition.DisplayName}: {error.Message}";
                    errors.Add(message);
                    var incomp = new ShaderVariantIncompatibility(
                        ShaderResourceIncompatibilityKind.MissingShaderVariant,
                        definition.DisplayName,
                        Stage: "Graphics",
                        Detail: error.Message);
                    diagnostics.RecordIncompatibility(incomp);
                    diagnostics.RecordDiagnostic("UrpColorPassFailed", "UrpPreparation", message, ShaderPreparationDiagnosticSeverity.Warning, definition.DisplayName);
                    diagnostics.RecordVariantReport(CompatibilityAndFallbackStage.BuildVariantDiagnosticReport(
                        reader, subShader, definition, compiledPass: null, ShaderExecutionMode.UnsupportedFallback,
                        CompatibilityAndFallbackStage.ResolveTargetBackendLabel(reader.Platform),
                        materialKeywords, [incomp], [message]));
                }
            }
        }

        var draws = operations.OfType<ShaderPreviewDraw>().ToArray();
        if (draws.Length == 0
            || (primaryUniversalForwardFailed && errors.Count > 0 && draws.All(ShaderPassFilter.IsSecondarySrpDefaultUnlit)))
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

        foreach (var draw in operations.OfType<ShaderPreviewDraw>())
        {
            foreach (var binding in draw.Pass.Stages.SelectMany(stage => stage.Textures))
            {
                string name = draw.TextureSource(binding.Name);
                if (textures.ContainsKey(name) || cameraTextures.Contains(name))
                {
                    continue;
                }

                bool depthInput = UrpPipelineRules.IsCameraDepthInput(name);
                if ((depthInput || UrpPipelineRules.IsCameraColorInput(name, textureSlots, reader))
                    && binding.Dimension == ShaderPreviewTextureDimension.Texture2D)
                {
                    if (sceneCameraTextures)
                    {
                        cameraTextures.Add(name);
                        continue;
                    }

                    textures.Add(name, depthInput
                        ? ShaderDefaultTextureResolver.CreateFarDepthTexture(reversedZ: false)
                        : ShaderDefaultTextureResolver.CreateSolidTexture([46, 46, 46, 255], 1));
                    continue;
                }

                textures.Add(name, CreateUniversalTexture(
                    name, binding.Dimension, material, textureSlots, reader,
                    loadExternalSources, resolveAsset, effectiveCache, sceneCameraTextures,
                    isLinear, cancellationToken, diagnostics));
            }
        }

        var finalOperations = sceneCameraTextures
            ? operations
            : UrpRenderPipelineProvider.Instance.PostProcessOperations(
                reader,
                subShader,
                operations,
                ShaderIdentificationStage.DefaultPreviewLights,
                values,
                textures,
                ShaderPreviewService.RenderSize);

        bool animated = CompatibilityAndFallbackStage.HasAnimatedOperationsCached(finalOperations);
        var structuredBuffers = UrpRenderPipelineProvider.Instance.CreateStructuredBuffers(
            ShaderIdentificationStage.DefaultPreviewLights,
            ShaderPreviewService.RenderSize);

        var fallbackNotes = diagnostics.ToFallbackNotesArray();
        var variantDiagnostics = diagnostics.ToVariantDiagnosticsArray();
        var fallbackKind = fallbackNotes.Length > 0
            ? ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback
            : ShaderPreviewFallbackKind.NativeCompiled;
        var executionMode = ResolveExecutionMode(reader.Platform, fallbackKind, variantDiagnostics);

        return new ShaderPreviewScene(
            reader.Name,
            ShaderPreviewGeometry.Sphere,
            animated,
            finalOperations,
            ShaderDefaultTextureResolver.DefaultPreviewAmbientLinear,
            ShaderIdentificationStage.DefaultPreviewLights,
            values,
            textures,
            Array.Empty<string>(),
            BuiltInLightingPass.None,
            null,
            cameraTextures)
        {
            SerializedShader = true,
            UniversalPipeline = true,
            LinearColorSpace = isLinear,
            PipelineKind = RenderPipelineKind.Urp,
            StructuredBuffers = structuredBuffers.Count > 0 ? structuredBuffers : null,
            RenderQueue = ShaderPassFilter.ResolveRenderQueue(material, subShader),
            FallbackKind = fallbackKind,
            ExecutionMode = executionMode,
            FallbackReason = fallbackNotes.Length > 0 ? string.Join("; ", fallbackNotes) : null,
            FallbackNotes = fallbackNotes,
            PreparationDiagnostics = diagnostics.ToDiagnosticsArray(),
            VariantDiagnostics = variantDiagnostics,
            IntValues = intValues.Count > 0 ? intValues : null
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
        ShaderPreviewSceneCache? cache = null,
        bool? projectLinearColorSpace = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        var reader = effectiveCache.GetOrAddReader(shader);
        if (reader is not LegacyShaderPreview)
        {
            var subShader = reader.SubShaders.FirstOrDefault(sub => IsUniversal(sub) && sub.Passes.Any(pass => pass.HasGraphicsProgram));
            if (subShader != null)
            {
                bool isTransparent = UrpRenderPipelineProvider.IsTransparentSurface(
                    subShader, material, null, ShaderPassFilter.ResolveRenderQueue(material, subShader));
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

        return (PrepareUniversal(shader, material, loadExternalSources, resolveAsset, cancellationToken, sceneCameraTextures, cache, projectLinearColorSpace), null);
    }

    private static void RecordUrpVariantReport(
        ShaderPreparationDiagnostics diagnostics,
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition definition,
        LegacyShaderPreviewPass preparedPass,
        HashSet<string> requestedKeywords)
    {
        var declared = reader.GetDeclaredKeywords(definition);
        var matchedSet = new HashSet<string>(preparedPass.Keywords, StringComparer.Ordinal);
        var droppedDeclared = new List<string>();
        foreach (string kw in requestedKeywords)
        {
            if (declared.Contains(kw) && !matchedSet.Contains(kw))
            {
                droppedDeclared.Add(kw);
            }
        }
        var incompatibilities = new List<ShaderVariantIncompatibility>();
        var notes = new List<string>();
        var mode = ShaderExecutionMode.OriginalNative;
        if (droppedDeclared.Count > 0)
        {
            droppedDeclared.Sort(StringComparer.Ordinal);
            string note = $"URP pass '{definition.DisplayName}' dropped declared keywords [{string.Join(", ", droppedDeclared)}]";
            diagnostics.RecordFallbackNote(note);
            diagnostics.RecordDiagnostic("UrpRelaxedVariantMatch", "UrpPreparation", note, ShaderPreparationDiagnosticSeverity.Warning, definition.DisplayName);
            incompatibilities.Add(new ShaderVariantIncompatibility(
                ShaderResourceIncompatibilityKind.MissingShaderVariant,
                definition.DisplayName,
                Stage: "Graphics",
                Detail: note));
            notes.Add(note);
            mode = ShaderExecutionMode.CompatibleTranslation;
        }
        diagnostics.RecordVariantReport(CompatibilityAndFallbackStage.BuildVariantDiagnosticReport(
            reader, subShader, definition, preparedPass, mode,
            CompatibilityAndFallbackStage.ResolveTargetBackendLabel(reader.Platform), requestedKeywords, incompatibilities, notes));
    }

    private static ShaderExecutionMode ResolveExecutionMode(
        ShaderCompilerPlatform platform,
        ShaderPreviewFallbackKind fallbackKind,
        ShaderVariantDiagnosticReport[] variantDiagnostics)
    {
        var resolved = ShaderExecutionMode.OriginalNative;
        for (int i = 0; i < variantDiagnostics.Length; i++)
        {
            var report = variantDiagnostics[i];
            if (report.ExecutionMode == ShaderExecutionMode.UnsupportedFallback)
            {
                return ShaderExecutionMode.UnsupportedFallback;
            }
            if (report.ExecutionMode == ShaderExecutionMode.ApproximateInterpretation)
            {
                resolved = ShaderExecutionMode.ApproximateInterpretation;
            }
            else if ((report.ExecutionMode == ShaderExecutionMode.CompatibleTranslation || report.Incompatibilities.Count > 0)
                && resolved == ShaderExecutionMode.OriginalNative)
            {
                resolved = ShaderExecutionMode.CompatibleTranslation;
            }
        }

        if (resolved == ShaderExecutionMode.OriginalNative
            && (fallbackKind == ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback
                || platform is ShaderCompilerPlatform.Vulkan or ShaderCompilerPlatform.D3D12
                    or ShaderCompilerPlatform.OpenGLCore or ShaderCompilerPlatform.GLES3Plus
                    or ShaderCompilerPlatform.Metal or ShaderCompilerPlatform.WebGPU))
        {
            return ShaderExecutionMode.CompatibleTranslation;
        }
        return resolved;
    }

    private static bool IsUniversal(ShaderPreviewSubShader subShader) =>
        subShader.Tags.TryGetValue("RenderPipeline", out string? pipeline)
        && (pipeline.Contains("Universal", StringComparison.OrdinalIgnoreCase)
            || pipeline.Contains("Lightweight", StringComparison.OrdinalIgnoreCase));

    private static ShaderPreviewTexture CreateUniversalTexture(
        string name,
        ShaderPreviewTextureDimension dimension,
        Material? material,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots,
        ShaderPreviewReader reader,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        bool reversedZ,
        bool linearColorSpace,
        CancellationToken cancellationToken,
        ShaderPreparationDiagnostics diagnostics)
    {
        bool slotLinear = linearColorSpace && !ShaderTextureDecoder.IsDataTextureSlot(name);
        if (material != null && textureSlots.TryGetValue(name, out var slot) && !slot.m_Texture.IsNull)
        {
            if (ShaderDefaultTextureResolver.IsRuntimeRenderTextureReference(slot.m_Texture, material.assetsFile, loadExternalSources, cancellationToken))
            {
                diagnostics.RecordFallbackNote($"Substituted neutral fallback texture for runtime RenderTexture slot '{name}'");
                if (dimension == ShaderPreviewTextureDimension.Texture2D)
                {
                    return ShaderDefaultTextureResolver.CreateSolidTexture([0, 0, 0, 255], 1);
                }
            }
            else
            {
                try
                {
                    var asset = ShaderPreviewService.ResolveReference(slot.m_Texture, material.assetsFile, loadExternalSources, resolveAsset, cancellationToken);
                    return ShaderTextureDecoder.ReadTexture(asset, dimension, linearColorSpace: slotLinear, cache: cache);
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
                {
                    string decodeDetail = $"Texture slot '{name}' could not be decoded ({ex.GetType().Name}: {ex.Message}); bound fallback default";
                    Logger.Warning($"Material texture '{name}' could not be read for the shader view: {ex.Message}");
                    diagnostics.RecordFallbackNote(decodeDetail);
                    diagnostics.RecordDiagnostic("TextureDecodeFallback", "UrpPreparation", decodeDetail, ShaderPreparationDiagnosticSeverity.Warning);
                    diagnostics.RecordIncompatibility(new ShaderVariantIncompatibility(
                        ShaderResourceIncompatibilityKind.MissingTextureBinding,
                        name,
                        Stage: "Pixel",
                        Detail: decodeDetail));
                }
            }
        }

        if (reader.TextureDefaults.TryGetValue(name, out string? declared))
        {
            return ShaderDefaultTextureResolver.CreateDeclaredTexture(name, declared, dimension, linearColorSpace: slotLinear, UrpRenderPipelineProvider.Instance, reversedZ);
        }

        if (UrpRenderPipelineProvider.Instance.TryProvideDefaultTexture(
            name, dimension, ShaderDefaultTextureResolver.DefaultPreviewAmbientLinear, reversedZ, linearColorSpace) is { } providerTexture)
        {
            return providerTexture;
        }

        if (dimension == ShaderPreviewTextureDimension.Texture2D && name.Contains("Shadowmap", StringComparison.OrdinalIgnoreCase))
        {
            return ShaderDefaultTextureResolver.CreateFarDepthTexture(reversedZ) with { Comparison = true };
        }

        return dimension switch
        {
            ShaderPreviewTextureDimension.Cube => ShaderDefaultTextureResolver.CreateReflectionProbe(ShaderDefaultTextureResolver.DefaultPreviewAmbientLinear, srgb: linearColorSpace),
            ShaderPreviewTextureDimension.Texture3D => new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 255, 255, 255], 1, 1, 1, 0,
                VolumeDepth: 1, Dimension: ShaderPreviewTextureDimension.Texture3D),
            ShaderPreviewTextureDimension.Texture2DArray => new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 255, 255, 255, 255, 255, 255, 255], 1, 1, 1, 0,
                ArraySize: 2, Dimension: ShaderPreviewTextureDimension.Texture2DArray),
            _ => ShaderDefaultTextureResolver.CreateSolidTexture(ShaderDefaultTextureResolver.ResolveNeutralUniversalFallbackColor(name), 1)
        };
    }
}

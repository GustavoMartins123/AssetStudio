using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Reflection;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Direct3D container extraction and reflection shared by native and translated routes,
/// matching SubShader/Pass/LightMode/keywords and preserving resolved render state and color space.
/// </summary>
internal static class BytecodeExtractionStage
{
    private static readonly string[] PreferredLightModes =
    [
        "UniversalForward",
        "UniversalForwardOnly",
        "LightweightForward",
        "ForwardBase",
        "Forward",
        "ForwardOnly",
        "GBuffer",
        "UniversalGBuffer",
        "Universal2D",
        "SRPDefaultUnlit",
        "Always"
    ];

    internal static ShaderPreviewScene PrepareD3d12DxilScene(
        Shader shader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights,
        ShaderPreviewSceneCache cache,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        bool sceneCameraTextures = false,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null,
        RenderPipelineKind? fallbackPipelineHint = null,
        string? targetBackend = null,
        bool? reversedZ = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lights ??= ShaderIdentificationStage.DefaultPreviewLights;
        if (lights.Count == 0 || lights.Count > 8)
        {
            throw new ArgumentException("The preview scene requires between one and eight directional lights.", nameof(lights));
        }

        var diagnostics = new ShaderPreparationDiagnostics();
        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        var intValues = new Dictionary<string, int>(StringComparer.Ordinal);
        var textureSlots = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
        var textureDefaults = new Dictionary<string, string>(StringComparer.Ordinal);
        if (shader.m_ParsedForm?.m_PropInfo?.m_Props is { } props)
        {
            foreach (var prop in props)
            {
                if (prop.m_Type == SerializedPropertyType.Texture)
                {
                    textureDefaults[prop.m_Name] = prop.m_DefTexture?.m_DefaultName ?? "white";
                }
                else if (prop.m_DefValue is { Length: >= 4 })
                {
                    values[prop.m_Name] = prop.m_Type is SerializedPropertyType.Color or SerializedPropertyType.Vector
                        ? new NumericsVector4(prop.m_DefValue[0], prop.m_DefValue[1], prop.m_DefValue[2], prop.m_DefValue[3])
                        : new NumericsVector4(prop.m_DefValue[0], 0f, 0f, 0f);
                }
            }
        }

        PropertyResolutionStage.ApplyMaterialSavedProperties(material, values, textureSlots, intValues);
        PropertyResolutionStage.PopulateTextureTransforms(shader.DisplayName, serialized: true, textureDefaults.Keys, textureSlots, values);

        var requestedKeywords = new HashSet<string>(material?.m_ValidKeywords ?? [], StringComparer.Ordinal);
        if (material?.m_InvalidKeywords is { Length: > 0 } invalidKeywords)
        {
            requestedKeywords.ExceptWith(invalidKeywords);
        }

        bool native = targetBackend == nameof(ShaderPreviewBackendKind.Direct3D12) ||
            targetBackend == null && GraphicsRouting.Current.Backend == ShaderPreviewBackendKind.Direct3D12;
        var extracted = MultiIrShaderExtractor.Extract(shader, ShaderCompilerPlatform.D3D12);
        var rejectedIncompatibilities = new List<ShaderVariantIncompatibility>();
        var candidate = SelectBestCandidate(
            shader,
            extracted,
            material,
            values,
            requestedKeywords,
            sceneOptions,
            isPassCompatible,
            rejectedIncompatibilities,
            native,
            out var pass,
            out bool usedIncompatibleFallback,
            out string? incompatibleFallbackReason);

        if (candidate == null || pass == null)
        {
            string summary = rejectedIncompatibilities.Count > 0
                ? $" ({string.Join("; ", rejectedIncompatibilities.ConvertAll(static x => x.Detail))})"
                : string.Empty;
            throw new NotSupportedException($"'{shader.DisplayName}' has no executable D3D12 vertex/pixel shader pass.{summary}");
        }

        var detectedPipeline = sceneOptions?.ScenePipeline
            ?? ResolvePipelineKind(shader, candidate.SubShaderIndex, fallbackPipelineHint);
        bool linearColorSpace = detectedPipeline == RenderPipelineKind.Hdrp
            || (sceneOptions?.ProjectLinearColorSpace ?? (detectedPipeline != RenderPipelineKind.BuiltIn));
        if (linearColorSpace)
        {
            PropertyResolutionStage.ConvertMaterialColorsToLinear(shader, values);
        }

        IRenderPipelineProvider provider = detectedPipeline switch
        {
            RenderPipelineKind.Hdrp => HdrpRenderPipelineProvider.Instance,
            RenderPipelineKind.Urp => UrpRenderPipelineProvider.Instance,
            _ => BuiltInRenderPipelineProvider.Instance
        };

        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        var cameraTextures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stage in pass.Stages)
            BindStageTextures(stage.Textures);

        void BindStageTextures(IReadOnlyList<ShaderPreviewTextureBinding> bindings)
        {
            for (int i = 0; i < bindings.Count; i++)
            {
                var binding = bindings[i];
                if (textures.ContainsKey(binding.Name) || cameraTextures.Contains(binding.Name))
                {
                    continue;
                }
                bool slotLinear = linearColorSpace && !ShaderTextureDecoder.IsDataTextureSlot(binding.Name);
                bool hasBoundSlot = material != null && textureSlots.TryGetValue(binding.Name, out var bound) && !bound.m_Texture.IsNull;
                bool isHdrpCameraInput = detectedPipeline == RenderPipelineKind.Hdrp
                    && binding.Dimension is ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Texture2DArray
                    && HdrpPipelineRules.IsHdrpCameraResourceInput(binding.Name);
                bool isUrpCameraInput = detectedPipeline == RenderPipelineKind.Urp
                    && binding.Dimension == ShaderPreviewTextureDimension.Texture2D
                    && (UrpPipelineRules.IsCameraDepthInput(binding.Name) || binding.Name is "_CameraOpaqueTexture" or "_ColorPyramidTexture");
                if (sceneCameraTextures && !hasBoundSlot && (isHdrpCameraInput || isUrpCameraInput))
                {
                    cameraTextures.Add(binding.Name);
                    continue;
                }
                if (hasBoundSlot && material != null && textureSlots.TryGetValue(binding.Name, out var slot))
                {
                    try
                    {
                        var texAsset = ShaderPreviewService.ResolveReference(slot.m_Texture, material.assetsFile, loadExternalSources, resolveAsset, cancellationToken);
                        textures[binding.Name] = ShaderTextureDecoder.ReadTexture(texAsset, binding.Dimension, linearColorSpace: slotLinear, cache: cache);
                        continue;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
                    {
                        if (sceneCameraTextures)
                        {
                            throw new Scene3DMaterialTextureException(
                                $"Material '{material.m_Name}', texture '{binding.Name}' (FileID {slot.m_Texture.m_FileID}, PathID {slot.m_Texture.m_PathID}): {ex.Message}", ex);
                        }
                        string detail = $"Texture slot '{binding.Name}' decode failed ({ex.GetType().Name}): {ex.Message}";
                        diagnostics.RecordFallbackNote(detail);
                        diagnostics.RecordDiagnostic("TextureDecodeFallback", "BytecodeExtraction", detail, ShaderPreparationDiagnosticSeverity.Warning, candidate.PassName);
                        diagnostics.RecordIncompatibility(new ShaderVariantIncompatibility(
                            ShaderResourceIncompatibilityKind.MissingTextureBinding,
                            binding.Name,
                            binding.Slot,
                            Stage: "Pixel",
                            Detail: detail));
                    }
                }

                string defName = textureDefaults.GetValueOrDefault(binding.Name, "white");
                bool useReversedZ = reversedZ ?? sceneCameraTextures;
                textures[binding.Name] = ShaderDefaultTextureResolver.CreateDeclaredTexture(
                    binding.Name, defName, binding.Dimension, linearColorSpace: slotLinear,
                    provider, reversedZ: useReversedZ);
            }
        }

        var droppedKeywords = new List<string>();
        var candidateKeywordSet = new HashSet<string>(candidate.Keywords, StringComparer.Ordinal);
        foreach (string kw in requestedKeywords)
        {
            if (!candidateKeywordSet.Contains(kw))
            {
                droppedKeywords.Add(kw);
            }
        }
        droppedKeywords.Sort(StringComparer.Ordinal);

        var incompatibilities = new List<ShaderVariantIncompatibility>(rejectedIncompatibilities);
        if (usedIncompatibleFallback)
        {
            string fallbackDetail = $"Selected incompatible D3D12/DXIL fallback pass '{candidate.PassName}' because no compatible variant matched: {incompatibleFallbackReason}";
            diagnostics.RecordFallbackNote(fallbackDetail);
            diagnostics.RecordDiagnostic("IncompatiblePassFallback", "BytecodeExtraction", fallbackDetail, ShaderPreparationDiagnosticSeverity.Warning, candidate.PassName);
        }
        if (droppedKeywords.Count > 0)
        {
            string dropNote = $"D3D12/DXIL pass '{candidate.PassName}' dropped requested keywords [{string.Join(", ", droppedKeywords)}]";
            diagnostics.RecordFallbackNote(dropNote);
            diagnostics.RecordDiagnostic("VariantKeywordsDropped", "BytecodeExtraction", dropNote, ShaderPreparationDiagnosticSeverity.Warning, candidate.PassName);
            incompatibilities.Add(new ShaderVariantIncompatibility(
                ShaderResourceIncompatibilityKind.MissingShaderVariant,
                candidate.PassName,
                Stage: "Graphics",
                Detail: dropNote));
        }

        var localKeywords = MergeDistinct(candidate.Vertex?.LocalKeywords, candidate.Fragment?.LocalKeywords);
        var globalKeywords = MergeDistinct(candidate.Vertex?.GlobalKeywords, candidate.Fragment?.GlobalKeywords);
        long requirements = 0;
        foreach (var stage in candidate.Stages)
            requirements |= stage.ShaderRequirements;
        string sourceIrFormat = candidate.Vertex?.Format == candidate.Fragment?.Format
            ? candidate.Vertex!.Format.ToString().ToUpperInvariant()
            : $"{candidate.Vertex?.Format}+{candidate.Fragment?.Format}".ToUpperInvariant();
        var executionMode = usedIncompatibleFallback
            ? ShaderExecutionMode.UnsupportedFallback
            : native ? ShaderExecutionMode.OriginalNative : ShaderExecutionMode.CompatibleTranslation;
        string resolvedTargetBackend = native ? nameof(ShaderPreviewBackendKind.Direct3D12)
            : !string.IsNullOrWhiteSpace(targetBackend)
            ? targetBackend
            : (ShaderPreviewRendererFactory.Default.PreferredBackend is { } preferredBackend
                ? preferredBackend.ToString()
                : CompatibilityAndFallbackStage.ResolveTargetBackendLabel(candidate.Platform));

        var report = new ShaderVariantDiagnosticReport(
            ShaderName: shader.DisplayName,
            SubShaderIndex: candidate.SubShaderIndex,
            PassName: candidate.PassName,
            LightMode: pass.LightMode,
            ExecutionMode: executionMode,
            SourceIrFormat: sourceIrFormat,
            TargetBackend: resolvedTargetBackend,
            MatchedKeywords: candidate.Keywords,
            LocalKeywords: localKeywords,
            GlobalKeywords: globalKeywords,
            DroppedKeywords: droppedKeywords,
            ShaderRequirements: requirements,
            Platform: candidate.Platform.ToString(),
            Incompatibilities: incompatibilities,
            Notes: diagnostics.ToFallbackNotesArray());
        diagnostics.RecordVariantReport(report);
        pass = pass with { ShaderRequirements = requirements, LocalKeywords = localKeywords,
            GlobalKeywords = globalKeywords, Platform = candidate.Platform.ToString(), DiagnosticReport = report };

        var draw = new ShaderPreviewDraw(pass, lights[0]);
        var operations = new List<ShaderPreviewOperation> { draw };
        bool isAnimated = CompatibilityAndFallbackStage.HasAnimatedOperationsCached(operations);
        var fallbackNotes = diagnostics.ToFallbackNotesArray();
        var structuredBuffers = provider.CreateStructuredBuffers(lights, ShaderPreviewService.RenderSize);

        return new ShaderPreviewScene(
            shader.DisplayName,
            ShaderPreviewGeometry.Sphere,
            isAnimated,
            operations,
            ShaderDefaultTextureResolver.DefaultPreviewAmbientLinear,
            lights,
            values,
            textures,
            droppedKeywords,
            BuiltInLightingPass.None,
            ImageEffect: null,
            cameraTextures)
        {
            SerializedShader = true,
            UniversalPipeline = detectedPipeline == RenderPipelineKind.Urp,
            PipelineKind = detectedPipeline,
            PipelineProvider = provider,
            LinearColorSpace = linearColorSpace,
            HdrpSettings = sceneOptions?.HdrpSettings,
            UrpSettings = sceneOptions?.UrpSettings,
            HasHeightFogVolumes = sceneOptions?.HasHeightFogVolumes == true,
            RenderQueue = ResolveRenderQueue(material, shader, candidate.SubShaderIndex),
            StructuredBuffers = structuredBuffers.Count > 0 ? structuredBuffers : null,
            FallbackKind = fallbackNotes.Length > 0
                ? ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback
                : ShaderPreviewFallbackKind.NativeCompiled,
            ExecutionMode = executionMode,
            FallbackReason = fallbackNotes.Length > 0 ? string.Join("; ", fallbackNotes) : null,
            FallbackNotes = fallbackNotes,
            PreparationDiagnostics = diagnostics.ToDiagnosticsArray(),
            VariantDiagnostics = diagnostics.ToVariantDiagnosticsArray(),
            IntValues = intValues.Count > 0 ? intValues : null
        };
    }

    private static ExtractedMultiIrProgram? SelectBestCandidate(
        Shader shader,
        IReadOnlyList<ExtractedMultiIrProgram> extracted,
        Material? material,
        IReadOnlyDictionary<string, NumericsVector4> values,
        HashSet<string> requestedKeywords,
        Scene3DShaderPrepareOptions? sceneOptions,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        List<ShaderVariantIncompatibility> rejectedIncompatibilities,
        bool native,
        out LegacyShaderPreviewPass? selectedPass,
        out bool usedIncompatibleFallback,
        out string? incompatibleFallbackReason)
    {
        usedIncompatibleFallback = false;
        incompatibleFallbackReason = null;
        ExtractedMultiIrProgram? bestCandidate = null;
        selectedPass = null;
        int bestScore = int.MinValue;

        ExtractedMultiIrProgram? incompatibleFallback = null;
        LegacyShaderPreviewPass? incompatiblePass = null;
        string? incompatibleReason = null;

        var preferredPipeline = sceneOptions?.ScenePipeline;
        var parsedSubShaders = shader.m_ParsedForm?.m_SubShaders;

        for (int i = 0; i < extracted.Count; i++)
        {
            var p = extracted[i];
            if (p.Vertex == null || p.Fragment == null)
            {
                rejectedIncompatibilities.Add(new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.MissingShaderVariant,
                    p.PassName,
                    Stage: p.Vertex == null ? "Vertex" : "Pixel",
                    Detail: $"D3D12 pass '{p.PassName}' (subshader {p.SubShaderIndex}) is missing vertex or pixel stage."));
                continue;
            }
            if (ShaderPassFilter.IsShaderPassDisabled(material, p.PassName)
                || ShaderPassFilter.IsShaderPassDisabled(material, p.LightMode))
            {
                continue;
            }

            int score = 0;
            if (preferredPipeline.HasValue && parsedSubShaders != null && p.SubShaderIndex >= 0 && p.SubShaderIndex < parsedSubShaders.Length)
            {
                var subPipeline = ResolveSubShaderPipeline(parsedSubShaders[p.SubShaderIndex]);
                if (subPipeline == preferredPipeline.Value)
                {
                    score += 500;
                }
                else if (subPipeline.HasValue && subPipeline.Value != preferredPipeline.Value)
                {
                    score -= 300;
                }
            }

            score -= p.SubShaderIndex * 20;

            string mode = string.IsNullOrEmpty(p.LightMode) ? "Always" : p.LightMode;
            int modeRank = GetLightModeRank(mode);
            if (modeRank >= 0)
            {
                score += 400 - modeRank * 30;
            }
            else if (mode.Equals("ShadowCaster", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("DepthOnly", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("DepthNormals", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("Meta", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("MotionVectors", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("SceneSelectionPass", StringComparison.OrdinalIgnoreCase)
                || mode.Equals("Picking", StringComparison.OrdinalIgnoreCase))
            {
                score -= 600;
            }

            int matched = 0;
            int extra = 0;
            for (int k = 0; k < p.Keywords.Count; k++)
            {
                string kw = p.Keywords[k];
                if (RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains(kw))
                {
                    score -= 1000;
                }
                else if (requestedKeywords.Contains(kw))
                {
                    matched++;
                    score += 80;
                }
                else
                {
                    extra++;
                    score -= 10;
                }
            }
            score -= (requestedKeywords.Count - matched) * 40;
            score -= extra;

            if (bestCandidate != null && (score < bestScore ||
                score == bestScore && (!native || DxilStageCount(p) <= DxilStageCount(bestCandidate))))
            {
                continue;
            }

            LegacyShaderPreviewPass previewPass;
            try
            {
                if (native && (p.Hull == null) != (p.Domain == null))
                    throw new InvalidDataException("Tessellation requires a hull and a domain shader.");
                var state = ResolveSerializedPassState(shader, p.SubShaderIndex, p.PassIndex, values);
                previewPass = new LegacyShaderPreviewPass(shader.DisplayName, p.PassName, mode, p.Keywords, state,
                    DxilStageReflector.BuildMergedD3d12Stage(p.Vertex, ShaderPreviewProgramKind.Vertex, native),
                    DxilStageReflector.BuildMergedD3d12Stage(p.Fragment, ShaderPreviewProgramKind.Pixel, native))
                {
                    Geometry = native && p.Geometry != null
                        ? DxilStageReflector.BuildMergedD3d12Stage(p.Geometry, ShaderPreviewProgramKind.Geometry, true) : null,
                    Hull = native && p.Hull != null
                        ? DxilStageReflector.BuildMergedD3d12Stage(p.Hull, ShaderPreviewProgramKind.Hull, true) : null,
                    Domain = native && p.Domain != null
                        ? DxilStageReflector.BuildMergedD3d12Stage(p.Domain, ShaderPreviewProgramKind.Domain, true) : null
                };
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                rejectedIncompatibilities.Add(new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.ValidationFailed,
                    p.PassName,
                    Stage: "Graphics",
                    Detail: $"D3D12 stage reflection failed for '{p.PassName}': {ex.Message}"));
                continue;
            }

            if (isPassCompatible != null && !isPassCompatible(previewPass))
            {
                string reason = CompatibilityAndFallbackStage.DescribePassIncompatibility(previewPass);
                rejectedIncompatibilities.Add(new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.RenderStateIncompatible,
                    p.PassName,
                    Stage: "Graphics",
                    Detail: reason));
                if (!native && incompatibleFallback == null)
                {
                    incompatibleFallback = p;
                    incompatiblePass = previewPass;
                    incompatibleReason = reason;
                }
                continue;
            }

            bestCandidate = p;
            selectedPass = previewPass;
            bestScore = score;
        }

        if (bestCandidate != null)
        {
            return bestCandidate;
        }

        if (incompatibleFallback != null)
        {
            rejectedIncompatibilities.Add(new ShaderVariantIncompatibility(
                ShaderResourceIncompatibilityKind.RenderStateIncompatible,
                incompatibleFallback.PassName,
                Stage: "Graphics",
                Detail: $"Selected incompatible fallback pass because no compatible D3D12 variant matched: {incompatibleReason}"));
            selectedPass = incompatiblePass;
            usedIncompatibleFallback = true;
            incompatibleFallbackReason = incompatibleReason;
            return incompatibleFallback;
        }

        return null;

        static int DxilStageCount(ExtractedMultiIrProgram program) =>
            (program.Vertex?.Format == ShaderIrFormat.Dxil ? 1 : 0) +
            (program.Fragment?.Format == ShaderIrFormat.Dxil ? 1 : 0);
    }

    private static int GetLightModeRank(string mode)
    {
        for (int i = 0; i < PreferredLightModes.Length; i++)
        {
            if (mode.Equals(PreferredLightModes[i], StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static RenderPipelineKind? ResolveSubShaderPipeline(SerializedSubShader subShader)
    {
        var tags = subShader.m_Tags?.tags;
        if (tags == null)
        {
            return null;
        }
        for (int i = 0; i < tags.Length; i++)
        {
            if (tags[i].Key.Equals("RenderPipeline", StringComparison.OrdinalIgnoreCase))
            {
                string v = tags[i].Value;
                if (v.Contains("HighDefinition", StringComparison.OrdinalIgnoreCase) || v.Contains("HDRP", StringComparison.OrdinalIgnoreCase))
                {
                    return RenderPipelineKind.Hdrp;
                }
                if (v.Contains("Universal", StringComparison.OrdinalIgnoreCase)
                    || v.Contains("URP", StringComparison.OrdinalIgnoreCase)
                    || v.Contains("Lightweight", StringComparison.OrdinalIgnoreCase)
                    || v.Contains("LWRP", StringComparison.OrdinalIgnoreCase))
                {
                    return RenderPipelineKind.Urp;
                }
            }
        }
        return null;
    }

    private static RenderPipelineKind ResolvePipelineKind(Shader shader, int subShaderIndex, RenderPipelineKind? fallbackHint)
    {
        if (shader.m_ParsedForm?.m_SubShaders is { } subs && subShaderIndex >= 0 && subShaderIndex < subs.Length)
        {
            var fromTag = ResolveSubShaderPipeline(subs[subShaderIndex]);
            if (fromTag.HasValue)
            {
                return fromTag.Value;
            }
        }
        return fallbackHint ?? RenderPipelineKind.BuiltIn;
    }

    private static int ResolveRenderQueue(Material? material, Shader shader, int subShaderIndex)
    {
        if (material != null && material.m_CustomRenderQueue >= 0)
        {
            return material.m_CustomRenderQueue;
        }
        if (shader.m_ParsedForm?.m_SubShaders is { } subs && subShaderIndex >= 0 && subShaderIndex < subs.Length)
        {
            var tags = subs[subShaderIndex].m_Tags?.tags;
            if (tags != null)
            {
                for (int i = 0; i < tags.Length; i++)
                {
                    if (tags[i].Key.Equals("Queue", StringComparison.OrdinalIgnoreCase))
                    {
                        return ParseRenderQueueTag(tags[i].Value);
                    }
                }
            }
        }
        return 2000;
    }

    private static int ParseRenderQueueTag(string queue)
    {
        if (string.IsNullOrEmpty(queue))
        {
            return 2000;
        }
        int offsetIndex = queue.IndexOfAny(['+', '-']);
        string baseName = offsetIndex >= 0 ? queue[..offsetIndex] : queue;
        int offset = offsetIndex >= 0 && int.TryParse(queue[offsetIndex..], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : 0;
        int baseQueue = baseName.Trim().ToLowerInvariant() switch
        {
            "background" => 1000,
            "geometry" => 2000,
            "alphatest" => 2450,
            "transparent" => 3000,
            "overlay" => 4000,
            var other => int.TryParse(other, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int number) ? number : 2000
        };
        return baseQueue + offset;
    }

    private static ShaderPreviewState ResolveSerializedPassState(
        Shader shader,
        int subShaderIndex,
        int passIndex,
        IReadOnlyDictionary<string, NumericsVector4> values)
    {
        if (shader.m_ParsedForm?.m_SubShaders is not { } subs
            || subShaderIndex < 0 || subShaderIndex >= subs.Length)
        {
            return new ShaderPreviewState();
        }
        var passes = subs[subShaderIndex].m_Passes;
        if (passes == null || passIndex < 0 || passIndex >= passes.Length)
        {
            return new ShaderPreviewState();
        }
        var state = passes[passIndex].m_State;
        if (state == null)
        {
            return new ShaderPreviewState();
        }

        bool hasRtBlend = state.rtBlend is { Length: > 0 };
        var primary = hasRtBlend
            ? DecodeBlend(state.rtBlend![0], values)
            : new PreviewRenderTargetBlendDesc(
                false,
                ShaderPreviewBlend.One,
                ShaderPreviewBlend.Zero,
                ShaderPreviewBlend.One,
                ShaderPreviewBlend.Zero,
                ShaderPreviewBlendOp.Add,
                ShaderPreviewBlendOp.Add,
                15);
        PreviewRenderTargetBlendDesc[]? colorTargetBlends = null;
        if (hasRtBlend && state.rtSeparateBlend && state.rtBlend!.Length > 1)
        {
            colorTargetBlends = new PreviewRenderTargetBlendDesc[state.rtBlend.Length];
            colorTargetBlends[0] = primary;
            for (int i = 1; i < state.rtBlend.Length; i++)
            {
                colorTargetBlends[i] = DecodeBlend(state.rtBlend[i], values);
            }
        }

        var front = DecodeStencilFace(state.stencilOp, state.stencilOpFront, values);
        var back = DecodeStencilFace(state.stencilOp, state.stencilOpBack, values);
        var defaultFace = new ShaderPreviewStencilFace(
            ShaderPreviewDepth.Always, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep);
        ShaderPreviewStencil? stencil = front == defaultFace && back == defaultFace
            ? null
            : new ShaderPreviewStencil(
                (byte)ReadStateInt(state.stencilRef, values, 0, 255, 0),
                (byte)ReadStateInt(state.stencilReadMask, values, 0, 255, 255),
                (byte)ReadStateInt(state.stencilWriteMask, values, 0, 255, 255),
                front,
                back);

        return new ShaderPreviewState
        {
            Cull = (ShaderPreviewCull)(1 + ReadStateInt(state.culling, values, 0, 2, 2)),
            ZTest = DecodeDepth(state.zTest, values, 4),
            ZWrite = ReadStateBool(state.zWrite, values, defaultValue: true),
            ZClip = state.zClip == null || ReadStateBool(state.zClip, values, defaultValue: true),
            Blend = primary.Blend,
            Source = primary.Source,
            Destination = primary.Destination,
            SourceAlpha = primary.SourceAlpha,
            DestinationAlpha = primary.DestinationAlpha,
            Operation = primary.Operation,
            AlphaOperation = primary.AlphaOperation,
            ColorMask = primary.ColorMask,
            ColorTargetBlends = colorTargetBlends,
            OffsetFactor = ReadStateFloat(state.offsetFactor, values, 0f),
            OffsetUnits = ReadStateInt(state.offsetUnits, values, int.MinValue, int.MaxValue, 0),
            Stencil = stencil,
            AlphaToMask = ReadStateBool(state.alphaToMask, values, defaultValue: false),
            Conservative = state.conservative != null && ReadStateBool(state.conservative, values, defaultValue: false)
        };

        static PreviewRenderTargetBlendDesc DecodeBlend(SerializedShaderRTBlendState blend, IReadOnlyDictionary<string, NumericsVector4> props)
        {
            var src = DecodeBlendFactor(blend.srcBlend, props, 1);
            var dst = DecodeBlendFactor(blend.destBlend, props, 0);
            var srcAlpha = DecodeBlendFactor(blend.srcBlendAlpha, props, 1);
            var dstAlpha = DecodeBlendFactor(blend.destBlendAlpha, props, 0);
            var op = (ShaderPreviewBlendOp)ReadStateInt(blend.blendOp, props, 0, 4, 0);
            var alphaOp = (ShaderPreviewBlendOp)ReadStateInt(blend.blendOpAlpha, props, 0, 4, 0);
            int mask = ReadStateInt(blend.colMask, props, 0, 15, 15);
            byte rgba = (byte)(((mask & 8) >> 3) | ((mask & 4) >> 1) | ((mask & 2) << 1) | ((mask & 1) << 3));
            bool enabled = src != ShaderPreviewBlend.One || dst != ShaderPreviewBlend.Zero
                || srcAlpha != ShaderPreviewBlend.One || dstAlpha != ShaderPreviewBlend.Zero
                || op != ShaderPreviewBlendOp.Add || alphaOp != ShaderPreviewBlendOp.Add;
            return new PreviewRenderTargetBlendDesc(enabled, src, dst, srcAlpha, dstAlpha, op, alphaOp, rgba);
        }

        static ShaderPreviewBlend DecodeBlendFactor(SerializedShaderFloatValue? field, IReadOnlyDictionary<string, NumericsVector4> props, int fallback) =>
            ReadStateInt(field, props, 0, 10, fallback) switch
            {
                0 => ShaderPreviewBlend.Zero,
                1 => ShaderPreviewBlend.One,
                2 => ShaderPreviewBlend.DstColor,
                3 => ShaderPreviewBlend.SrcColor,
                4 => ShaderPreviewBlend.OneMinusDstColor,
                5 => ShaderPreviewBlend.SrcAlpha,
                6 => ShaderPreviewBlend.OneMinusSrcColor,
                7 => ShaderPreviewBlend.DstAlpha,
                8 => ShaderPreviewBlend.OneMinusDstAlpha,
                9 => ShaderPreviewBlend.SrcAlphaSaturate,
                10 => ShaderPreviewBlend.OneMinusSrcAlpha,
                _ => ShaderPreviewBlend.One
            };

        static ShaderPreviewDepth DecodeDepth(SerializedShaderFloatValue? field, IReadOnlyDictionary<string, NumericsVector4> props, int fallback)
        {
            int v = ReadStateInt(field, props, 0, 8, fallback);
            return v == 0 ? ShaderPreviewDepth.Off : (ShaderPreviewDepth)v;
        }

        static ShaderPreviewStencilFace DecodeStencilFace(SerializedStencilOp? shared, SerializedStencilOp? face, IReadOnlyDictionary<string, NumericsVector4> props)
        {
            var comp = ResolveFaceValue(shared?.comp, face?.comp, 8);
            var passOp = ResolveFaceValue(shared?.pass, face?.pass, 0);
            var failOp = ResolveFaceValue(shared?.fail, face?.fail, 0);
            var zFailOp = ResolveFaceValue(shared?.zFail, face?.zFail, 0);
            return new ShaderPreviewStencilFace(
                DecodeDepth(comp, props, 8),
                (ShaderPreviewStencilOp)(1 + ReadStateInt(passOp, props, 0, 7, 0)),
                (ShaderPreviewStencilOp)(1 + ReadStateInt(failOp, props, 0, 7, 0)),
                (ShaderPreviewStencilOp)(1 + ReadStateInt(zFailOp, props, 0, 7, 0)));
        }

        static SerializedShaderFloatValue? ResolveFaceValue(SerializedShaderFloatValue? all, SerializedShaderFloatValue? face, float implicitValue)
        {
            if (face == null)
            {
                return all;
            }
            bool faceHasProp = !string.IsNullOrEmpty(face.name) && face.name != "<noninit>";
            if (faceHasProp || face.val != implicitValue)
            {
                return face;
            }
            if (all != null && string.Equals(all.name, "<noninit>", StringComparison.Ordinal)
                && face.name is not null && !string.Equals(face.name, "<noninit>", StringComparison.Ordinal))
            {
                return face;
            }
            return all;
        }

        static float ReadStateFloat(SerializedShaderFloatValue? field, IReadOnlyDictionary<string, NumericsVector4> props, float fallback)
        {
            if (field == null)
            {
                return fallback;
            }
            float raw = field.val;
            if (!string.IsNullOrEmpty(field.name) && field.name != "<noninit>" && props.TryGetValue(field.name, out var prop))
            {
                raw = prop.X;
            }
            return float.IsFinite(raw) ? raw : fallback;
        }

        static bool ReadStateBool(SerializedShaderFloatValue? field, IReadOnlyDictionary<string, NumericsVector4> props, bool defaultValue)
        {
            if (field == null)
            {
                return defaultValue;
            }
            return MathF.Abs(ReadStateFloat(field, props, defaultValue ? 1f : 0f)) >= 0.5f;
        }

        static int ReadStateInt(SerializedShaderFloatValue? field, IReadOnlyDictionary<string, NumericsVector4> props, int min, int max, int fallback)
        {
            float raw = ReadStateFloat(field, props, fallback);
            double rounded = Math.Round(raw, MidpointRounding.AwayFromZero);
            if (rounded >= min && rounded <= max)
            {
                return (int)rounded;
            }
            if (field != null && float.IsFinite(field.val))
            {
                double defRounded = Math.Round(field.val, MidpointRounding.AwayFromZero);
                if (defRounded >= min && defRounded <= max)
                {
                    return (int)defRounded;
                }
            }
            return Math.Clamp(fallback, min, max);
        }
    }

    private static string[] MergeDistinct(string[]? first, string[]? second)
    {
        if ((first == null || first.Length == 0) && (second == null || second.Length == 0))
        {
            return Array.Empty<string>();
        }
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (first != null)
        {
            for (int i = 0; i < first.Length; i++) set.Add(first[i]);
        }
        if (second != null)
        {
            for (int i = 0; i < second.Length; i++) set.Add(second[i]);
        }
        var arr = new string[set.Count];
        set.CopyTo(arr);
        Array.Sort(arr, StringComparer.Ordinal);
        return arr;
    }
}

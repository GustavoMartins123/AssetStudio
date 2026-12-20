using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    private static ShaderPreviewScene PrepareCore(Shader? shader, ShaderPreviewReader reader, Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources, Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken, IReadOnlyList<ShaderPreviewLight>? lights,
        RenderPipelineRegistry? pipelineRegistry, bool sceneCameraTextures, ShaderPreviewSceneCache cache,
        Scene3DShaderPrepareOptions? sceneOptions, bool forceLinearSkybox,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null,
        RenderPipelineKind? fallbackPipelineHint = null,
        bool hdrpDecalProjector = false,
        bool urpDecalProjector = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool unity2019_3 = shader?.version is [2019, 3, ..];
        bool windowParallax = unity2019_3 && reader.Name == EffectPreviewAssets.WindowShader;
        lights ??= PreviewLights;
        if (lights.Count == 0 || lights.Count > 8)
        {
            throw new ArgumentException("The preview scene requires between one and eight directional lights.", nameof(lights));
        }
        bool serialized = reader is not LegacyShaderPreview;
        var sceneEffect = unity2019_3 ? ScenePostProcessingPreview.Find(reader.Name) : null;
        var volumetricEffect = unity2019_3 ? VolumetricCameraPreview.Find(reader.Name) : null;
        var cameraPreview = sceneEffect ?? volumetricEffect ?? (shader != null && serialized ? SerializedCameraShaderPreview.Find(reader.Name) : null);
        var terrainPass = sceneOptions == null && shader?.version is [2019, 3, ..] ? TerrainShaderPreview.Find(reader.Name) : null;
        if (terrainPass is TerrainPreviewPass.Basemap or TerrainPreviewPass.Normalmap or TerrainPreviewPass.HeightCopy or TerrainPreviewPass.LayerChannel)
        {
            cameraPreview = new SerializedCameraShaderPreview(reader.Name, [0], false);
        }
        uint depthBlitSamples = cameraPreview?.DepthBlitSamples ?? 0;
        bool textShader = serialized && TextMeshProShaderPreview.IsTextShader(reader.Name);
        bool guiShader = serialized && SerializedGuiShaderPreview.IsGuiDraw(reader.Name);
        bool uiElements = shader?.version is [2019, 3, ..] && reader.Name == SerializedGuiShaderPreview.UiElements;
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
        if (sceneOptions is { ShaderVectors: { } shaderVectors, ScenePipeline: not RenderPipelineKind.Hdrp })
        {
            foreach (var (name, value) in shaderVectors)
                values.TryAdd(name, value);
        }
        if (serialized)
        {
            UnityChanToonPreview.SetGlobals(reader, values);
        }
        foreach (string name in reader.TextureDefaults.Keys.Concat(textureSlots.Keys).Distinct(StringComparer.Ordinal))
        {
            string uniform = serialized ? name + "_ST" : Unity53ShaderPasses.TextureTransform(reader.Name, name);
            values[uniform] = textureSlots.TryGetValue(name, out var slot)
                ? BuildTextureScaleOffset(slot)
                : new NumericsVector4(1, 1, 0, 0);
        }

        string? shadowFilter = serialized ? SerializedCameraShaderPreview.ShadowFilter(reader.Name) : Unity53ShaderPasses.ShadowFilter(reader.Name);
        var lightingPass = shadowFilter != null ? BuiltInLightingPass.CollectShadows :
            reader.Name == "Hidden/Internal-DeferredShading" ? BuiltInLightingPass.DeferredLighting : BuiltInLightingPass.None;
        var registry = pipelineRegistry ?? RenderPipelineRegistry.Default;
        IRenderPipelineProvider pipelineProvider;
        ShaderPreviewSubShader subShader;
        RenderPipelineKind? effectiveFallbackHint = serialized
            && lightingPass == BuiltInLightingPass.None
            && cameraPreview == null
            && !guiShader
            && !uiElements
                ? fallbackPipelineHint
                : null;
        if (hdrpDecalProjector || sceneOptions?.ScenePipeline == RenderPipelineKind.Hdrp)
        {
            pipelineProvider = HdrpRenderPipelineProvider.Instance;
            subShader = HdrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader)
                ?? throw new NotSupportedException($"'{reader.Name}' has no executable High Definition Render Pipeline SubShader.");
        }
        else if (sceneOptions?.UseUniversalPipeline == true)
        {
            pipelineProvider = UrpRenderPipelineProvider.Instance;
            subShader = UrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader)
                ?? throw new NotSupportedException($"'{reader.Name}' has no executable Universal Render Pipeline SubShader.");
        }
        else if (ReferenceEquals(registry, RenderPipelineRegistry.Default))
        {
            var readerPipeline = RenderPipelineDetector.Detect(reader, effectiveFallbackHint);
            if (readerPipeline == RenderPipelineKind.Urp)
            {
                // Respect Unity SubShader priority order: when the first executable SubShader is URP
                // (explicit tag/name/LightMode, URP CBuffer signature, or URP project fallback hint),
                // do not let BuiltInRenderPipelineProvider skip past it or reject tagless URP globals.
                var urpSub = UrpRenderPipelineProvider.Instance.SelectSubShader(reader, shadowFilter)
                    ?? UrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
                if (urpSub != null)
                {
                    pipelineProvider = UrpRenderPipelineProvider.Instance;
                    subShader = urpSub;
                }
                else if (effectiveFallbackHint == RenderPipelineKind.Urp && RenderPipelineDetector.Detect(reader) != RenderPipelineKind.Urp)
                {
                    pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
                }
                else
                {
                    throw new NotSupportedException($"'{reader.Name}' has no executable Universal Render Pipeline SubShader.");
                }
            }
            else if (readerPipeline == RenderPipelineKind.Hdrp)
            {
                var hdrpSub = HdrpRenderPipelineProvider.Instance.SelectSubShader(reader, shadowFilter)
                    ?? HdrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
                if (hdrpSub != null)
                {
                    pipelineProvider = HdrpRenderPipelineProvider.Instance;
                    subShader = hdrpSub;
                }
                else
                {
                    pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
                }
            }
            else
            {
                pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
            }
        }
        else
        {
            pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
        }
        var detectedPipelineKind = sceneOptions?.ScenePipeline
            ?? (pipelineProvider.Kind != RenderPipelineKind.BuiltIn
                ? pipelineProvider.Kind
                : RenderPipelineDetector.Detect(subShader, reader.Name));
        bool isBuiltInPipeline = pipelineProvider.Kind == RenderPipelineKind.BuiltIn;
        bool linearColorSpace = forceLinearSkybox || detectedPipelineKind != RenderPipelineKind.BuiltIn;
        if (linearColorSpace)
        {
            ConvertMaterialColorsToLinear(shader, values);
        }
        var effectivePassPredicate = isPassCompatible ?? (sceneOptions != null && !forceLinearSkybox ? IsSceneCompatiblePass : null);
        var geometry = forceLinearSkybox ? ShaderPreviewGeometry.Skybox :
            lightingPass != BuiltInLightingPass.None ? ShaderPreviewGeometry.ScreenQuad :
            subShader.Tags.GetValueOrDefault("PreviewType", "sphere").ToLowerInvariant() switch
        {
            "sphere" or "plane" when reader.Name.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase) ||
                reader.Name.Contains("/Particles/", StringComparison.OrdinalIgnoreCase) => ShaderPreviewGeometry.Particles,
            "sphere" when reader.Name.Equals("Hidden/FogVolume", StringComparison.Ordinal) => ShaderPreviewGeometry.Volume,
            "sphere" when windowParallax || subShader.Tags.ContainsKey("WaterMode") ||
                reader.Name.StartsWith("UI/", StringComparison.Ordinal) => ShaderPreviewGeometry.Plane,
            "sphere" => ShaderPreviewGeometry.Sphere,
            "plane" or "quad" => ShaderPreviewGeometry.Plane,
            "skybox" => ShaderPreviewGeometry.Skybox,
            "terrain" => ShaderPreviewGeometry.Terrain,
            "particles" or "particle" => ShaderPreviewGeometry.Particles,
            _ when sceneOptions != null => ShaderPreviewGeometry.Sphere,
            var type => throw new NotSupportedException($"Unsupported ShaderLab PreviewType '{type}'.")
        };
        pipelineProvider.ConfigureInitialValues(reader, subShader, material, values);
        if (!forceLinearSkybox)
        {
            if (textShader)
            {
                geometry = ShaderPreviewGeometry.Text;
                TextMeshProShaderPreview.SetDrawProperties(values);
            }
            if (guiShader)
            {
                geometry = ShaderPreviewGeometry.Plane;
                SerializedGuiShaderPreview.SetProperties(reader.Name, values);
            }
            if (uiElements)
            {
                geometry = ShaderPreviewGeometry.UiElements;
            }
            if (textShader || reader.Name.StartsWith("UI/", StringComparison.OrdinalIgnoreCase))
            {
                values.TryAdd("unity_GUIZTestMode", new NumericsVector4(8, 0, 0, 0));
            }
        }
        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        string? sampleFontName = null;
        TerrainPreviewMesh? terrainMesh = null;
        IReadOnlyDictionary<string, NumericsVector4[]>? terrainArrays = null;
        if (shader != null && terrainPass is { } terrain)
        {
            terrainMesh = TerrainShaderPreview.Prepare(shader, terrain, values, textures, resolveAsset,
                Resolve<AssetStudio.Object>, Resolve<Texture>, cancellationToken, out terrainArrays);
            if (terrainMesh != null)
            {
                geometry = ShaderPreviewGeometry.Terrain;
            }
        }
        var passes = ExpandPasses(shader, reader, subShader, pipelineProvider, (owner, reference) => Resolve(owner.assetsFile, reference), cache, cancellationToken)
            .Select(item => (item.Reader, item.Sub, Pass: item.Reader is LegacyShaderPreview legacy
                ? WithReaderLock(legacy, () => Unity53ShaderPasses.ReadLightMode(legacy, item.Pass))
                : item.Pass))
            .ToArray();
        var allPassDefinitions = passes.Select(item => item.Pass).ToArray();
        var enabledPassDefinitions = allPassDefinitions
            .Where(pass => !IsShaderPassDisabled(material, pass.Name)
                && !IsShaderPassDisabled(material, pass.LightMode))
            .ToArray();
        int renderQueue = ResolveRenderQueue(material, subShader);
        bool urpTransparent = pipelineProvider.Kind == RenderPipelineKind.Urp
            && UrpRenderPipelineProvider.IsTransparentSurface(subShader, material, values, renderQueue);
        var hdrpColorPass = pipelineProvider.Kind == RenderPipelineKind.Hdrp
            ? (hdrpDecalProjector
                ? HdrpRenderPipelineProvider.SelectDecalProjectorPass(reader.Name, enabledPassDefinitions, sceneOptions?.HdrpSettings)
                : HdrpRenderPipelineProvider.SelectColorPass(reader.Name, enabledPassDefinitions, values, renderQueue, sceneOptions?.HdrpSettings))
            : null;
        var urpDecalPass = urpDecalProjector && pipelineProvider.Kind == RenderPipelineKind.Urp
            ? UrpRenderPipelineProvider.SelectDecalProjectorPass(reader.Name, enabledPassDefinitions, sceneOptions?.UrpSettings, material)
            : null;
        bool rendering2D = sceneOptions is { UseUniversalPipeline: true, Use2DRenderer: true }
            && !urpDecalProjector
            && geometry != ShaderPreviewGeometry.Skybox;
        var renderer2DPass = rendering2D ? UrpRenderPipelineProvider.Select2DPass(enabledPassDefinitions) : null;
        var materialKeywords = new HashSet<string>(material?.m_ValidKeywords ?? [], StringComparer.Ordinal);
        var invalidMaterialKeywords = new HashSet<string>(material?.m_InvalidKeywords ?? [], StringComparer.Ordinal);
        materialKeywords.ExceptWith(invalidMaterialKeywords);
        var enabled = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        if (material == null)
        {
            enabled.UnionWith(reader.DefaultKeywords);
        }
        pipelineProvider.ConfigureKeywords(reader, subShader, material, enabled, values, textureSlots);
        enabled.ExceptWith(invalidMaterialKeywords);
        if (sceneOptions?.TerrainLayers is { } layerGroup)
        {
            foreach (var (name, texture) in layerGroup.Textures) textures[name] = texture;
            foreach (var (name, value) in layerGroup.Values) values[name] = value;
            if (pipelineProvider.Kind == RenderPipelineKind.Hdrp)
            {
                HdrpTerrainLit.ConfigureKeywords(layerGroup, enabled);
            }
            else
            {
                if (layerGroup.HasNormals) enabled.Add("_NORMALMAP");
                if (layerGroup.HasMasks) enabled.Add("_MASKMAP");
                if (layerGroup.LayerCount > 4) enabled.Remove("_TERRAIN_BLEND_HEIGHT");
                enabled.Remove("_TERRAIN_INSTANCED_PERPIXEL_NORMAL");
            }
            // The uploaded patches already contain heightmap positions and normals.
            enabled.Remove("INSTANCING_ON");
        }
        if (forceLinearSkybox)
        {
            enabled.Remove("UNITY_COLORSPACE_GAMMA");
        }
        if (cameraPreview?.SceneKeyword is { } sceneKeyword)
        {
            enabled.Add(sceneKeyword);
        }
        if (terrainMesh != null && textures.ContainsKey("_Normal0"))
        {
            enabled.Add("_NORMALMAP");
        }
        if (lightingPass == BuiltInLightingPass.CollectShadows)
        {
            enabled.Remove("SHADOWS_OFF");
            enabled.UnionWith(["SHADOWS_NATIVE", "SHADOWS_SINGLE_CASCADE"]);
        }
        else if (lightingPass == BuiltInLightingPass.DeferredLighting)
        {
            enabled.Add("UNITY_HDR_ON");
        }
        var known = new HashSet<string>(passes.Where(item => item.Pass.Type == PassType.Normal && item.Pass.HasGraphicsProgram)
            .SelectMany(item => WithReaderLock(item.Reader, () => item.Reader.GetDeclaredKeywords(item.Pass))), StringComparer.Ordinal);
        // Unity's keyword list belongs to the material. A program observes only the keywords its shader declares.
        string[] unusedKeywords = materialKeywords.Except(known, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        string[] missingKeywords = unusedKeywords.Where(reader.PropertyKeywords.Contains).ToArray();
        List<string>? fallbackNotes = null;
        void RecordFallbackNote(string note)
        {
            if (string.IsNullOrWhiteSpace(note))
            {
                return;
            }
            fallbackNotes ??= new List<string>(2);
            if (!fallbackNotes.Contains(note, StringComparer.Ordinal))
            {
                fallbackNotes.Add(note);
            }
        }
        if (missingKeywords.Length != 0)
        {
            if (!pipelineProvider.AllowRelaxedKeywordMatching)
            {
                throw new NotSupportedException($"There is no compiled D3D11 variant for declared material keywords [{string.Join(", ", missingKeywords)}].");
            }
            RecordFallbackNote($"Relaxed keyword match (missing compiled variant keywords: {string.Join(", ", missingKeywords)})");
        }

        var operations = new List<ShaderPreviewOperation>();
        List<string>? srpPassErrors = null;
        bool primaryUniversalForwardFailed = false;
        for (int passIndex = 0; passIndex < passes.Length; passIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cameraPreview != null && !cameraPreview.PassIndices.Contains(passIndex))
            {
                continue;
            }
            var (owner, ownerSub, definition) = passes[passIndex];
            if (definition.Type == PassType.Grab)
            {
                operations.Add(new ShaderPreviewGrab(definition.Name, definition.CaptureOnce));
                continue;
            }
            bool isColorPass = hdrpColorPass != null ? ReferenceEquals(definition, hdrpColorPass)
                : urpDecalPass != null ? ReferenceEquals(definition, urpDecalPass)
                : rendering2D ? ReferenceEquals(definition, renderer2DPass) : WithReaderLock(owner, () =>
                    pipelineProvider is UrpRenderPipelineProvider urp
                        ? urp.IsColorPass(owner, definition, enabledPassDefinitions, lightingPass, lights.Count,
                            sceneOptions?.UrpSettings, urpTransparent)
                        : pipelineProvider.IsColorPass(owner, definition, enabledPassDefinitions, lightingPass, lights.Count));
            if (!isColorPass
                || IsShaderPassDisabled(material, definition.Name)
                || IsShaderPassDisabled(material, definition.LightMode))
            {
                continue;
            }
            bool additive = isBuiltInPipeline && IsMode(definition, "ForwardAdd");
            try
            {
                IReadOnlySet<string> basePassKeywords = serialized && isBuiltInPipeline
                    ? UnityChanToonPreview.PassKeywords(owner, definition, values, enabled)
                    : enabled;
                LegacyShaderPreviewPass pass;
                if (hdrpColorPass != null)
                {
                    pass = WithReaderLock(owner, () => hdrpDecalProjector
                        ? HdrpRenderPipelineProvider.PrepareDecalProjectorPass(
                            owner, ownerSub, definition, basePassKeywords, values, effectivePassPredicate, sceneOptions?.HdrpSettings)
                        : HdrpRenderPipelineProvider.PreparePass(
                            owner, ownerSub, definition, basePassKeywords, values, effectivePassPredicate, sceneOptions?.HdrpSettings, sceneOptions, renderQueue));
                }
                else if (urpDecalPass != null)
                {
                    var (decalKw, decalAllowed) = WithReaderLock(owner, () =>
                        UrpRenderPipelineProvider.BuildDecalProjectorPassKeywords(owner, definition, basePassKeywords, sceneOptions?.UrpSettings));
                    pass = WithReaderLock(owner, () =>
                        PrepareUniversalPassBestMatch(owner, ownerSub, definition, decalKw, values, decalAllowed, effectivePassPredicate));
                }
                else
                {
                    pass = PrepareColorPassWithFallback(
                        owner, ownerSub, definition, pipelineProvider, basePassKeywords, values,
                        forceLinearSkybox ? null : sceneOptions,
                        forceLinearSkybox ? null : effectivePassPredicate,
                        out bool usedFallbackVariant);
                    if (usedFallbackVariant)
                    {
                        RecordFallbackNote($"Degraded color pass '{definition.DisplayName}' to minimal/relaxed Scene 3D variant");
                    }
                }
                if (additive)
                {
                    for (int i = 1; i < lights.Count; i++)
                    {
                        operations.Add(new ShaderPreviewDraw(pass, lights[i]));
                    }
                }
                else
                {
                    LegacyShaderPreviewPass? instancedPass = null;
                    bool eligibleForInstancing = sceneOptions != null
                        && !forceLinearSkybox
                        && !hdrpDecalProjector
                        && !urpDecalProjector
                        && renderQueue <= 2500
                        && geometry is ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
                        && sceneOptions.TerrainLayers == null
                        && !IsPassTransparentForInstancing(pass, values, renderQueue)
                        && (hdrpColorPass == null || hdrpColorPass.LightMode is not ("DBufferMesh" or "DBufferProjector" or "DistortionVectors"));
                    if (eligibleForInstancing)
                    {
                        instancedPass = TryPrepareInstancedPassVariant(owner, ownerSub, definition, pass, values, effectivePassPredicate);
                    }
                    var draw = new ShaderPreviewDraw(pass, lights[0], geometry == ShaderPreviewGeometry.Skybox ? GetSkyboxSide(pass) : -1)
                    {
                        InstancedPass = instancedPass
                    };
                    if (guiShader && SerializedGuiShaderPreview.IsRoundedRect(reader.Name))
                    {
                        draw = draw with { VectorArrays = SerializedGuiShaderPreview.RoundedRectArrays };
                    }
                    operations.Add(draw);
                }
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                if (!isBuiltInPipeline)
                {
                    srpPassErrors ??= [];
                    srpPassErrors.Add($"{owner.Name} · {definition.DisplayName}. {error.Message}");
                    if (IsPrimaryUniversalForwardMode(definition.LightMode))
                    {
                        primaryUniversalForwardFailed = true;
                    }
                    continue;
                }
                throw new NotSupportedException($"{owner.Name} · {definition.DisplayName}. {error.Message}", error);
            }
        }
        var preparedDraws = operations.OfType<ShaderPreviewDraw>().ToArray();
        if (sceneOptions is { ScenePipeline: RenderPipelineKind.Hdrp, ShaderVectors.Count: > 0 })
        {
            foreach (var draw in preparedDraws)
            {
                foreach (var stage in draw.Pass.Stages)
                foreach (var buffer in stage.Buffers)
                foreach (var parameter in buffer.Parameters)
                    if (sceneOptions.ShaderVectors.TryGetValue(parameter.Name, out var value)) values.TryAdd(parameter.Name, value);
                if (draw.InstancedPass != null && !ReferenceEquals(draw.InstancedPass, draw.Pass))
                {
                    foreach (var stage in draw.InstancedPass.Stages)
                    foreach (var buffer in stage.Buffers)
                    foreach (var parameter in buffer.Parameters)
                        if (sceneOptions.ShaderVectors.TryGetValue(parameter.Name, out var value)) values.TryAdd(parameter.Name, value);
                }
            }
        }
        if (preparedDraws.Length == 0
            || (primaryUniversalForwardFailed && srpPassErrors is { Count: > 0 } && preparedDraws.All(IsSecondarySrpDefaultUnlit)))
        {
            string message = srpPassErrors is { Count: > 0 }
                ? $"'{reader.Name}' has no usable {pipelineProvider.DisplayName} pass. {string.Join(" ", srpPassErrors)}"
                : $"'{reader.Name}' has no D3D11 pass for the {pipelineProvider.DisplayName} preview scene.";
            throw new NotSupportedException(message);
        }

        if (textShader && material == null)
        {
            textures.Add(ImageEffectPreview.MainTexture, TextMeshProShaderPreview.CreateGlyphAtlas(values));
        }
        if (uiElements)
        {
            SerializedGuiShaderPreview.PrepareUiElements(values, textures, RenderSize);
        }
        ImageEffectPass? imageEffect = null;
        if (cameraPreview != null && shader != null)
        {
            operations = [.. cameraPreview.Prepare(operations, values, textures, RenderSize)];
            if (sceneEffect != null)
            {
                operations = [.. ScenePostProcessingPreview.Prepare(shader, reader.Name, operations, values, textures,
                    resolveAsset, Resolve<Texture>, RenderSize, cancellationToken)];
            }
            if (volumetricEffect != null)
            {
                operations = [.. VolumetricCameraPreview.Prepare(shader, reader.Name, operations, textures,
                    RenderSize, cancellationToken)];
            }
            if (terrainArrays != null)
            {
                operations = [operations.OfType<ShaderPreviewDraw>().Single() with { VectorArrays = terrainArrays }];
            }
            PostProcessingV2Preview.LoadResources(reader.Name, shader, values, textures, RenderSize,
                resolveAsset, Resolve<MonoScript>, Resolve<Texture>, cancellationToken);
            if (PostProcessingV2MonitorPreview.Handles(reader.Name))
            {
                operations = [.. PostProcessingV2MonitorPreview.Prepare(shader, reader.Name, operations.OfType<ShaderPreviewDraw>().Single(),
                    ResolvePostProcessingResources(), RenderSize, Resolve<AssetStudio.Object>, Resolve<Shader>,
                    copy => Prepare(copy, null, loadExternalSources, resolveAsset, cancellationToken, lights))];
            }
            else if (reader.Name == PostProcessingV2ReflectionPreview.Name)
            {
                operations = [.. PostProcessingV2ReflectionPreview.Prepare(shader, operations.OfType<ShaderPreviewDraw>().ToArray(),
                    ResolvePostProcessingResources(), values, textures, RenderSize, Resolve<AssetStudio.Object>, Resolve<Texture>)];
            }
            else if (reader.Name == PostProcessingV2MultiScalePreview.Name)
            {
                operations = [.. PostProcessingV2MultiScalePreview.Prepare(shader, operations.OfType<ShaderPreviewDraw>().ToArray(),
                    ResolvePostProcessingResources(), RenderSize, Resolve<AssetStudio.Object>)];
            }
            geometry = ShaderPreviewGeometry.ScreenQuad;
            imageEffect = cameraPreview.Effect;
        }
        else if (shader != null && SplashShadowPreview.IsShadowEffect(reader.Name))
        {
            operations = [.. SplashShadowPreview.Prepare(shader, reader.Name, operations.Cast<ShaderPreviewDraw>().ToArray(), lights[0], RenderSize, cancellationToken)];
        }
        else if (shader != null && LegacyLightEffectsPreview.IsLightEffect(reader.Name))
        {
            var effect = LegacyLightEffectsPreview.Prepare(shader, reader.Name, operations.Cast<ShaderPreviewDraw>().Single(),
                resolveAsset, Resolve<AssetStudio.Object>, Resolve<Texture>, cancellationToken);
            textures.Add(effect.TextureName, effect.Texture);
            operations = [.. effect.Draws];
            geometry = ShaderPreviewGeometry.ScreenQuad;
        }
        else if (operations is [ShaderPreviewDraw update] && CustomRenderTexturePreview.UsesUpdateZones(update))
        {
            operations = [CustomRenderTexturePreview.Prepare(update, RenderSize)];
            geometry = ShaderPreviewGeometry.ScreenQuad;
        }
        else if (shader != null && material == null && reader.Name == TreeBillboardPreview.ShaderName)
        {
            TreeBillboardPreview.Prepare(shader, values, textures, Resolve<Shader>, Resolve<Texture>, cancellationToken);
        }
        else if (pipelineProvider.Kind != RenderPipelineKind.Hdrp && geometry is ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane &&
            operations.All(operation => operation is ShaderPreviewDraw draw && draw.Pass.LightMode.Equals("Always", StringComparison.OrdinalIgnoreCase)))
        {
            // An image effect chooses a pass for its blit. Its passes are not successive draws on the material sphere.
            var draws = operations.Cast<ShaderPreviewDraw>();
            var cameraPasses = draws.Where(draw => draw.Pass.Fragment.Textures.Any(texture =>
                BuiltInLightingPreview.IsSurfaceTexture(texture.Name))).ToArray();
            if (cameraPasses.Length > 0)
            {
                // The legacy light prepass has separate encoded and linear accumulation passes.
                // The preview displays the linear light buffer.
                var draw = cameraPasses.Length == 1 ? cameraPasses[0] : cameraPasses.FirstOrDefault(candidate =>
                    candidate.Pass.Keywords.Contains("DIRECTIONAL") && candidate.Pass.State is
                        { Blend: true, Source: ShaderPreviewBlend.One, Destination: ShaderPreviewBlend.One });
                if (draw == null)
                {
                    throw new NotSupportedException($"'{reader.Name}' requires a camera driver to choose its fullscreen pass.");
                }
                geometry = ShaderPreviewGeometry.ScreenQuad;
                operations = [draw];
            }
            else
            {
                var (effectDraws, effectPass) = ImageEffectPreview.SelectDraws(draws, RenderSize);
                if (effectDraws != null && effectPass is { } selected)
                {
                    imageEffect = selected;
                    geometry = selected == ImageEffectPass.ObjectMotion ? ShaderPreviewGeometry.Sphere : ShaderPreviewGeometry.ScreenQuad;
                    operations = [.. effectDraws];
                    ImageEffectPreview.SetParameters(selected, values, RenderSize);
                }
            }
        }

        if (shader != null && unity2019_3 && RainRipplePreview.Handles(reader.Name))
        {
            RainRipplePreview.AddRipplePass(shader, material, operations, textures,
                loadExternalSources, resolveAsset, cancellationToken);
        }

        operations = [.. pipelineProvider.PostProcessOperations(reader, subShader, operations, lights, values, textures, RenderSize)];

        HashSet<string> cameraTextures = [with(StringComparer.Ordinal)];
        if (geometry == ShaderPreviewGeometry.ScreenQuad && !ImageEffectPreview.HasAnimatedInput(imageEffect))
        {
            foreach (string name in operations.OfType<ShaderPreviewProgramOperation>()
                .SelectMany(operation => operation.Stages.SelectMany(stage => stage.Textures)
                    .Select(binding => operation.TextureSource(binding.Name))))
            {
                if (BuiltInLightingPreview.IsSurfaceTexture(name) || name == BuiltInLightingPreview.CameraDepth ||
                    (imageEffect == ImageEffectPass.TargetHighlight && name == ScenePostProcessingPreview.HighlightMask) ||
                    (imageEffect == ImageEffectPass.Bokeh && name == ImageEffectPreview.BokehBlurredColor) ||
                    (imageEffect == ImageEffectPass.MotionBlur && name == MotionPreview.MotionTexture) ||
                    (MotionPreview.UsesUnityMotionTexture(imageEffect) && name == MotionPreview.UnityMotionTexture) ||
                    (imageEffect == ImageEffectPass.ScreenSpaceReflection && name == ScreenSpaceReflectionPreview.CameraReflections) ||
                    (imageEffect == ImageEffectPass.SkinDeformation && MotionPreview.IsSkinTexture(name)) ||
                    (lightingPass == BuiltInLightingPass.CollectShadows && name == BuiltInLightingPreview.ShadowMap))
                {
                    cameraTextures.Add(name);
                }
            }
            bool needsCameraColor = cameraPreview?.UsesCameraColor ?? (imageEffect.HasValue && imageEffect != ImageEffectPass.SkinDeformation);
            if (needsCameraColor && (imageEffect is ImageEffectPass.Bokeh or ImageEffectPass.ExposureHistogram or ImageEffectPass.TemporalAntialiasing ||
                !textureSlots.TryGetValue(ImageEffectPreview.MainTexture, out var source) || source.m_Texture.IsNull))
            {
                cameraTextures.Add(ImageEffectPreview.MainTexture);
            }
        }
        if (sceneCameraTextures && !isBuiltInPipeline && pipelineProvider.Kind != RenderPipelineKind.Hdrp)
        {
            foreach (var draw in operations.OfType<ShaderPreviewDraw>())
            {
                foreach (var binding in draw.Pass.Stages.SelectMany(stage => stage.Textures))
                {
                    if (binding.Dimension != ShaderPreviewTextureDimension.Texture2D || draw.Inputs?.ContainsKey(binding.Name) == true)
                    {
                        continue;
                    }

                    string name = draw.TextureSource(binding.Name);
                    if (!textures.ContainsKey(name) && (IsCameraDepthInput(name) || IsCameraColorInput(name, textureSlots, reader)))
                    {
                        cameraTextures.Add(name);
                    }
                }
            }
        }
        NoisePreviewSettings? noiseSettings = null;
        if (shader != null && imageEffect == ImageEffectPass.Noise)
        {
            var noise = NoisePreview.Read(shader, Resolve<Texture>, cancellationToken);
            noiseSettings = noise.Settings;
            textures.Add(NoisePreview.GrainTexture, ReadTexture(noise.Grain, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false, cache: cache));
            textures.Add(NoisePreview.ScratchTexture, ReadTexture(noise.Scratch, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false, cache: cache));
        }
        HashSet<string> captures = [with(StringComparer.Ordinal)];
        var renderedTargets = new HashSet<ShaderPreviewRenderTarget>();
        var writtenBuffers = new HashSet<ShaderPreviewComputeBuffer>();
        var copiedMips = new Dictionary<ShaderPreviewRenderTarget, HashSet<int>>();
        for (int opIndex = 0; opIndex < operations.Count; opIndex++)
        {
            _ = operations[opIndex] switch
            {
                ShaderPreviewGrab grab => captures.Add(grab.TextureName),
                ShaderPreviewCopyMip copy => PrepareCopyMip(copy),
                ShaderPreviewPresentSlice present => PreparePresentSlice(present),
                ShaderPreviewDispatch dispatch => PrepareDispatch(dispatch),
                ShaderPreviewDraw draw => PrepareDraw(draw, opIndex)
            };
        }

        bool PrepareCopyMip(ShaderPreviewCopyMip copy)
        {
            if (!renderedTargets.Contains(copy.Source) || copy.Source == copy.Destination ||
                copy.Source.ArraySize != 1 || copy.Destination.ArraySize != 1 || copy.Source.Format != copy.Destination.Format ||
                copy.Destination.Size is <= 0 or > RenderSize || copy.Destination.Height != copy.Destination.Size ||
                copy.Source.Height != copy.Source.Size ||
                copy.Destination.MipLevels < 2 ||
                copy.Destination.MipLevels > 1 + System.Numerics.BitOperations.Log2((uint)copy.Destination.Size) ||
                (uint)copy.Mip >= (uint)copy.Destination.MipLevels || copy.Source.Size != copy.Destination.Size >> copy.Mip)
            {
                throw new InvalidDataException($"Invalid mip copy to '{copy.Destination.Name}'.");
            }
            if (!copiedMips.TryGetValue(copy.Destination, out var mips))
            {
                mips = [];
                copiedMips.Add(copy.Destination, mips);
            }
            mips.Add(copy.Mip);
            if (mips.Count == copy.Destination.MipLevels)
            {
                renderedTargets.Add(copy.Destination);
            }
            return true;
        }

        bool PreparePresentSlice(ShaderPreviewPresentSlice present)
        {
            var source = present.Source;
            if (!renderedTargets.Contains(source) ||
                source is not { ArraySize: > 1, MipLevels: 1, Size: RenderSize, Height: RenderSize, Format: PreviewTextureFormat.Rgba8Unorm } ||
                (uint)present.Slice >= (uint)source.ArraySize)
            {
                throw new InvalidDataException($"Render target slice '{source.Name}[{present.Slice}]' cannot be displayed.");
            }
            return true;
        }

        bool PrepareDispatch(ShaderPreviewDispatch dispatch)
        {
            try
            {
                PrepareInputs(dispatch, output: null);
                foreach (var binding in dispatch.Kernel.Outputs)
                {
                    if (binding.Dimension is ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Texture2DArray)
                    {
                        var target = dispatch.TextureOutputs?.GetValueOrDefault(binding.Name);
                        if (target is not { UnorderedAccess: true, MipLevels: 1 } || target.Size is <= 0 or > RenderSize ||
                            target.Height != target.Size ||
                            target.Dimension != binding.Dimension || target.ArraySize is <= 0 or > 2048 ||
                            dispatch.Inputs?.Values.Contains(target) == true)
                        {
                            throw new InvalidDataException($"Invalid writable texture for '{binding.Name}'.");
                        }
                        renderedTargets.Add(target);
                        continue;
                    }
                    if (binding.Dimension.HasValue)
                    {
                        throw new NotSupportedException($"Compute output '{binding.Name}' requires an unsupported texture dimension.");
                    }
                    var buffer = dispatch.ComputeBuffers?.GetValueOrDefault(binding.Name)
                        ?? throw new InvalidDataException($"No writable buffer is bound for '{binding.Name}'.");
                    if (dispatch.Kernel.Stage.StructuredBuffers.Any(input => dispatch.ComputeBuffers!.GetValueOrDefault(input.Name) == buffer))
                    {
                        throw new InvalidDataException($"Compute buffer '{buffer.Name}' is bound for both read and write.");
                    }
                    writtenBuffers.Add(buffer);
                }
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                throw new NotSupportedException($"{dispatch.Kernel.ShaderName}/{dispatch.Kernel.Name}. {error.Message}", error);
            }
            return true;
        }

        bool PrepareDraw(ShaderPreviewDraw draw, int operationIndex)
        {
            var pass = draw.Pass;
            try
            {
                PrepareInputs(draw, draw.Output);
                foreach (string name in pass.Stages.SelectMany(stage => stage.Buffers).SelectMany(buffer => buffer.Parameters)
                    .Select(parameter => parameter.Name).Where(name => name.EndsWith("_TexelSize", StringComparison.Ordinal)))
                {
                    string slot = name[..^"_TexelSize".Length];
                    string textureName = draw.TextureSource(slot);
                    if (draw.Inputs?.ContainsKey(slot) != true && !textures.ContainsKey(textureName) && !captures.Contains(textureName) &&
                        (reader.TextureDefaults.ContainsKey(textureName) || textureSlots.ContainsKey(textureName)))
                    {
                        PrepareTexture(textureName, ShaderPreviewTextureDimension.Texture2D);
                    }
                }
                if (draw.InstancedPass != null && !ReferenceEquals(draw.InstancedPass, pass))
                {
                    try
                    {
                        var instDraw = draw with { Pass = draw.InstancedPass };
                        PrepareInputs(instDraw, draw.Output);
                        foreach (string name in draw.InstancedPass.Stages.SelectMany(stage => stage.Buffers).SelectMany(buffer => buffer.Parameters)
                            .Select(parameter => parameter.Name).Where(name => name.EndsWith("_TexelSize", StringComparison.Ordinal)))
                        {
                            string slot = name[..^"_TexelSize".Length];
                            string textureName = draw.TextureSource(slot);
                            if (draw.Inputs?.ContainsKey(slot) != true && !textures.ContainsKey(textureName) && !captures.Contains(textureName) &&
                                (reader.TextureDefaults.ContainsKey(textureName) || textureSlots.ContainsKey(textureName)))
                            {
                                PrepareTexture(textureName, ShaderPreviewTextureDimension.Texture2D);
                            }
                        }
                    }
                    catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                    {
                        operations[operationIndex] = draw with { InstancedPass = null };
                    }
                }
                if (draw.Output is { } output)
                {
                    ValidateOutputTarget(output);
                    renderedTargets.Add(output);
                }
                if (draw.AdditionalOutputs is { Count: > 0 } extraOutputs)
                {
                    foreach (var extra in extraOutputs)
                    {
                        ValidateOutputTarget(extra);
                        renderedTargets.Add(extra);
                    }
                }

                void ValidateOutputTarget(ShaderPreviewRenderTarget target)
                {
                    int maxSize = target.ArraySize == 1 ? MaxDrawTargetSize : RenderSize;
                    bool depthIndependent = draw.UseSceneDepthForOutput ||
                        (pass.State.ZTest is ShaderPreviewDepth.Always or ShaderPreviewDepth.Off && pass.State.Stencil == null);
                    if ((!depthIndependent && ((draw.Geometry ?? geometry) != ShaderPreviewGeometry.ScreenQuad || pass.State.ZWrite)) ||
                        pass.State.AlphaToMask ||
                        target.Size <= 0 || target.Size > maxSize || target.Height <= 0 || target.Height > maxSize ||
                        target.MipLevels != 1 || target.ArraySize is <= 0 or > 2048 ||
                        (target.ArraySize > 1 && (!depthIndependent || target.Height != target.Size)))
                    {
                        throw new NotSupportedException($"Unsupported state for render target '{target.Name}'.");
                    }
                }
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                throw new NotSupportedException($"{pass.ShaderName} · {pass.LightMode} {pass.PassName}. {error.Message}", error);
            }
            return true;
        }

        ShaderPreviewDraw? shadowCasterDraw = null;
        ShaderPreviewDraw? forwardAddDraw = null;
        ShaderPreviewDraw? hdrpDepthDraw = null;
        ShaderPreviewDraw? hdrpDecalBufferDepthDraw = null;
        ShaderPreviewDraw? hdrpDecalEmissiveDraw = null;
        ShaderPreviewDraw? urpDepthNormalsDraw = null;
        ShaderPreviewDraw? urpDecalEmissiveDraw = null;
        bool isHdrpDistortionOnly = hdrpColorPass != null && IsMode(hdrpColorPass, "DistortionVectors");
        ShaderPreviewDraw? hdrpDistortionDraw = isHdrpDistortionOnly && preparedDraws.Length > 0 ? preparedDraws[0] : null;
        if (hdrpDecalProjector && values.TryGetValue("_AffectEmission", out var affectEmission) && affectEmission.X != 0f)
        {
            var emissiveDef = passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram &&
                IsMode(p.Pass, "DecalProjectorForwardEmissive") &&
                !IsShaderPassDisabled(material, p.Pass.Name) && !IsShaderPassDisabled(material, p.Pass.LightMode));
            if (emissiveDef.Pass != null)
            {
                var emissivePass = WithReaderLock(emissiveDef.Reader, () => HdrpRenderPipelineProvider.PrepareDecalProjectorEmissivePass(
                    emissiveDef.Reader, emissiveDef.Sub, emissiveDef.Pass, enabled, values, effectivePassPredicate, sceneOptions?.HdrpSettings));
                hdrpDecalEmissiveDraw = new(emissivePass, lights[0]);
                PrepareInputs(hdrpDecalEmissiveDraw, output: null);
            }
        }
        if (urpDecalProjector && urpDecalPass != null && !IsMode(urpDecalPass, "DecalProjectorForwardEmissive")
            && (sceneOptions?.UrpSettings is null or { DecalTechnique: not 2 })
            && (!values.TryGetValue("_AffectEmission", out var urpAffectEmission) || urpAffectEmission.X != 0f))
        {
            var emissiveDef = passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram &&
                IsMode(p.Pass, "DecalProjectorForwardEmissive") &&
                !IsShaderPassDisabled(material, p.Pass.Name) && !IsShaderPassDisabled(material, p.Pass.LightMode));
            if (emissiveDef.Pass != null)
            {
                try
                {
                    var (emissiveKw, emissiveAllowed) = WithReaderLock(emissiveDef.Reader, () =>
                        UrpRenderPipelineProvider.BuildDecalProjectorPassKeywords(emissiveDef.Reader, emissiveDef.Pass, enabled, sceneOptions?.UrpSettings));
                    var emissivePass = WithReaderLock(emissiveDef.Reader, () =>
                        PrepareUniversalPassBestMatch(emissiveDef.Reader, emissiveDef.Sub, emissiveDef.Pass, emissiveKw, values, emissiveAllowed, effectivePassPredicate));
                    var candidateEmissive = new ShaderPreviewDraw(emissivePass, lights[0]);
                    PrepareInputs(candidateEmissive, output: null);
                    urpDecalEmissiveDraw = candidateEmissive;
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                {
                    urpDecalEmissiveDraw = null;
                }
            }
        }
        if (!hdrpDecalProjector && !urpDecalProjector && !forceLinearSkybox
            && pipelineProvider.Kind == RenderPipelineKind.Urp
            && sceneOptions?.UrpSettings is { RequiresDepthNormalsPrepass: true } urpPrepassSettings
            && renderQueue <= 2500)
        {
            var depthNormalsDef = passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
                && (IsMode(p.Pass, "DepthNormals") || IsMode(p.Pass, "DepthNormalsOnly"))
                && !IsShaderPassDisabled(material, p.Pass.Name)
                && !IsShaderPassDisabled(material, p.Pass.LightMode));
            if (depthNormalsDef.Pass != null)
            {
                try
                {
                    var dnKeywords = new HashSet<string>(enabled, StringComparer.Ordinal);
                    var dnAllowed = new HashSet<string>(StringComparer.Ordinal);
                    var dnDeclared = WithReaderLock(depthNormalsDef.Reader, () => depthNormalsDef.Reader.GetDeclaredKeywords(depthNormalsDef.Pass));
                    if (urpPrepassSettings.DecalLayers && dnDeclared.Contains("_WRITE_RENDERING_LAYERS"))
                    {
                        dnKeywords.Add("_WRITE_RENDERING_LAYERS");
                        dnAllowed.Add("_WRITE_RENDERING_LAYERS");
                    }
                    var dnPass = WithReaderLock(depthNormalsDef.Reader, () =>
                        PrepareUniversalPassBestMatch(depthNormalsDef.Reader, depthNormalsDef.Sub, depthNormalsDef.Pass, dnKeywords, values, dnAllowed, effectivePassPredicate));
                    var instancedDnPass = TryPrepareInstancedPassVariant(
                        depthNormalsDef.Reader, depthNormalsDef.Sub, depthNormalsDef.Pass, dnPass, values, effectivePassPredicate);
                    var candidateDn = new ShaderPreviewDraw(dnPass, lights[0]) { InstancedPass = instancedDnPass };
                    PrepareInputs(candidateDn, output: null);
                    urpDepthNormalsDraw = EnsureInstancedDrawInputs(candidateDn);
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                {
                    urpDepthNormalsDraw = null;
                }
            }
        }
        if (!hdrpDecalProjector && !isHdrpDistortionOnly && sceneOptions?.ScenePipeline == RenderPipelineKind.Hdrp
            && hdrpColorPass is { LightMode: not ("DBufferMesh" or "DBufferProjector") } && renderQueue <= 2500)
        {
            var color = preparedDraws[0].Pass;
            bool needsDepth = color.State.ZTest == ShaderPreviewDepth.Equal;
            if (needsDepth || sceneOptions.HdrpSettings is { Decals: true })
            {
                bool isForwardOnly = color.LightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase);
                string depthMode = isForwardOnly ? "DepthForwardOnly" : "DepthOnly";
                var depth = FindDepthPass(depthMode);
                if (depth.Pass == null && isForwardOnly)
                {
                    depth = FindDepthPass("DepthOnly");
                }
                if (depth.Pass != null)
                {
                    var pass = WithReaderLock(depth.Reader, () => HdrpRenderPipelineProvider.PreparePass(
                        depth.Reader, depth.Sub, depth.Pass, enabled, values, effectivePassPredicate, sceneOptions.HdrpSettings, sceneOptions, renderQueue));
                    var instancedDepthPass = TryPrepareInstancedPassVariant(
                        depth.Reader, depth.Sub, depth.Pass, pass, values, effectivePassPredicate);
                    hdrpDepthDraw = new(pass, lights[0]) { InstancedPass = instancedDepthPass };
                    PrepareInputs(hdrpDepthDraw, output: null);
                    hdrpDepthDraw = EnsureInstancedDrawInputs(hdrpDepthDraw);

                    if (sceneOptions.HdrpSettings is { Decals: true })
                    {
                        if (pass.Keywords.Contains("WRITE_DECAL_BUFFER") || pass.Keywords.Contains("WRITE_DECAL_BUFFER_AND_RENDERING_LAYER"))
                        {
                            hdrpDecalBufferDepthDraw = hdrpDepthDraw;
                        }
                        else
                        {
                            var decalDepthPass = WithReaderLock(depth.Reader, () => HdrpRenderPipelineProvider.TryPrepareDecalBufferDepthPass(
                                depth.Reader, depth.Sub, depth.Pass, enabled, values, effectivePassPredicate, sceneOptions.HdrpSettings, sceneOptions, renderQueue));
                            if (decalDepthPass != null)
                            {
                                var instancedDecalDepthPass = TryPrepareInstancedPassVariant(
                                    depth.Reader, depth.Sub, depth.Pass, decalDepthPass, values, effectivePassPredicate);
                                var candidateDecalDepth = new ShaderPreviewDraw(decalDepthPass, lights[0]) { InstancedPass = instancedDecalDepthPass };
                                try
                                {
                                    PrepareInputs(candidateDecalDepth, output: null);
                                    hdrpDecalBufferDepthDraw = EnsureInstancedDrawInputs(candidateDecalDepth);
                                }
                                catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                                {
                                    hdrpDecalBufferDepthDraw = null;
                                }
                            }
                        }
                    }
                }
                else if (needsDepth)
                {
                    throw new NotSupportedException($"HDRP pass '{color.PassName}' tests for equal depth and requires '{depthMode}'.");
                }

                (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass) FindDepthPass(string mode) =>
                    passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram &&
                        p.Pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase) &&
                        !IsShaderPassDisabled(material, p.Pass.Name) && !IsShaderPassDisabled(material, p.Pass.LightMode));
            }
        }
        if (!hdrpDecalProjector && !isHdrpDistortionOnly && pipelineProvider.Kind == RenderPipelineKind.Hdrp
            && sceneOptions?.ScenePipeline == RenderPipelineKind.Hdrp
            && (!values.TryGetValue("_DistortionEnable", out var distortionEnable) || distortionEnable.X != 0f))
        {
            var distortionDef = passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram &&
                IsMode(p.Pass, "DistortionVectors") &&
                !IsShaderPassDisabled(material, p.Pass.Name) && !IsShaderPassDisabled(material, p.Pass.LightMode));
            if (distortionDef.Pass != null)
            {
                try
                {
                    var distortionPass = WithReaderLock(distortionDef.Reader, () => HdrpRenderPipelineProvider.PreparePass(
                        distortionDef.Reader, distortionDef.Sub, distortionDef.Pass, enabled, values, effectivePassPredicate,
                        sceneOptions.HdrpSettings, sceneOptions, renderQueue));
                    var candidateDistortion = new ShaderPreviewDraw(distortionPass, lights[0]);
                    PrepareInputs(candidateDistortion, output: null);
                    hdrpDistortionDraw = candidateDistortion;
                }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                {
                    hdrpDistortionDraw = null;
                }
            }
        }
        if (!hdrpDecalProjector && !urpDecalProjector && sceneOptions != null && !forceLinearSkybox
            && geometry is ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles)
        {
            if (!IsShaderPassDisabled(material, "ShadowCaster"))
            {
                shadowCasterDraw = pipelineProvider.Kind == RenderPipelineKind.Hdrp
                    ? (hdrpColorPass is { LightMode: "DBufferMesh" or "DBufferProjector" or "DistortionVectors" }
                        ? null
                        : TryPrepareHdrpShadowCasterDraw(passes, material, enabled, values, lights[0], effectivePassPredicate, cancellationToken))
                    : TryPrepareShadowCasterDraw(passes, pipelineProvider, enabled, values, lights[0], effectivePassPredicate, cancellationToken);
            }
            if (isBuiltInPipeline && sceneOptions.EnableAdditionalLights && !IsShaderPassDisabled(material, "ForwardAdd"))
            {
                forwardAddDraw = TryPrepareBuiltInForwardAddDraw(passes, pipelineProvider, enabled, values, lights[0], sceneOptions, effectivePassPredicate, cancellationToken);
            }
        }

        bool animated = ImageEffectPreview.HasAnimatedInput(imageEffect) || imageEffect is ImageEffectPass.SunShafts or ImageEffectPass.Noise
                or ImageEffectPass.SkinDeformation or ImageEffectPass.PostProcessingGrain ||
            MotionPreview.UsesHistory(imageEffect) ||
            geometry == ShaderPreviewGeometry.Particles || HasAnimatedOperations(operations) ||
            (hdrpDecalEmissiveDraw != null && HasAnimatedOperations([hdrpDecalEmissiveDraw])) ||
            (urpDecalEmissiveDraw != null && HasAnimatedOperations([urpDecalEmissiveDraw])) ||
            (hdrpDistortionDraw != null && !isHdrpDistortionOnly && HasAnimatedOperations([hdrpDistortionDraw]));

        if (shadowCasterDraw != null)
        {
            try
            {
                PrepareInputs(shadowCasterDraw, output: null);
                shadowCasterDraw = EnsureInstancedDrawInputs(shadowCasterDraw);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                shadowCasterDraw = null;
            }
        }
        if (forwardAddDraw != null)
        {
            try
            {
                PrepareInputs(forwardAddDraw, output: null);
                forwardAddDraw = EnsureInstancedDrawInputs(forwardAddDraw);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                forwardAddDraw = null;
            }
        }

        var structuredBuffers = pipelineProvider.CreateStructuredBuffers(lights, RenderSize);
        return new ShaderPreviewScene(reader.Name, geometry, animated, operations, PreviewAmbientLinear, lights, values, textures,
            unusedKeywords, lightingPass, imageEffect, cameraTextures)
        {
            NoiseSettings = noiseSettings, SerializedShader = serialized, DepthBlitSamples = depthBlitSamples,
            StereoLayout = cameraTextures.Contains(ImageEffectPreview.MainTexture) ? cameraPreview?.StereoLayout : null,
            TerrainMesh = terrainMesh, SampleFontName = sampleFontName,
            UniversalPipeline = detectedPipelineKind == RenderPipelineKind.Urp,
            HdrpSettings = sceneOptions?.HdrpSettings,
            UrpSettings = sceneOptions?.UrpSettings,
            HasHeightFogVolumes = sceneOptions?.HasHeightFogVolumes == true,
            RenderQueue = renderQueue,
            PipelineKind = detectedPipelineKind, PipelineProvider = pipelineProvider,
            StructuredBuffers = structuredBuffers.Count > 0 ? structuredBuffers : null,
            LinearColorSpace = linearColorSpace,
            HdrpDepthDraw = hdrpDepthDraw,
            HdrpDecalBufferDepthDraw = hdrpDecalBufferDepthDraw,
            HdrpDecalEmissiveDraw = hdrpDecalEmissiveDraw,
            UrpDepthNormalsDraw = urpDepthNormalsDraw,
            UrpDecalEmissiveDraw = urpDecalEmissiveDraw,
            IsHdrpDistortionOnly = isHdrpDistortionOnly,
            HdrpDistortionDraw = hdrpDistortionDraw,
            ShadowCasterDraw = shadowCasterDraw,
            ForwardAddDraw = forwardAddDraw,
            FallbackKind = fallbackNotes is { Count: > 0 }
                ? ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback
                : ShaderPreviewFallbackKind.NativeCompiled,
            FallbackNotes = fallbackNotes is { Count: > 0 }
                ? fallbackNotes.ToArray()
                : Array.Empty<string>()
        };

        T Resolve<T>(SerializedFile source, PPtr<T> reference) where T : AssetStudio.Object =>
            ResolveReference(reference, source, loadExternalSources, resolveAsset, cancellationToken);

        MonoBehaviour ResolvePostProcessingResources() =>
            PostProcessingResourcesPreview.Find(shader!, resolveAsset, Resolve<MonoScript>, cancellationToken);

        ShaderPreviewDraw EnsureInstancedDrawInputs(ShaderPreviewDraw targetDraw)
        {
            if (targetDraw.InstancedPass == null || ReferenceEquals(targetDraw.InstancedPass, targetDraw.Pass))
            {
                return targetDraw;
            }
            try
            {
                PrepareInputs(targetDraw with { Pass = targetDraw.InstancedPass }, output: null);
                return targetDraw;
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                return targetDraw with { InstancedPass = null };
            }
        }

        void PrepareInputs(ShaderPreviewProgramOperation operation, ShaderPreviewRenderTarget? output)
        {
            foreach (var binding in operation.Stages.SelectMany(stage => stage.Textures))
            {
                if (depthBlitSamples != 0 && binding.Name == ImageEffectPreview.MainTexture)
                {
                    continue;
                }
                if (operation.Inputs?.TryGetValue(binding.Name, out var target) == true)
                {
                    if (binding.Dimension != target.Dimension || target == output || !renderedTargets.Contains(target))
                    {
                        throw new InvalidDataException($"Render target '{target.Name}' is incompatible or unavailable for '{binding.Name}'.");
                    }
                    continue;
                }
                PrepareTexture(operation.TextureSource(binding.Name), binding.Dimension);
            }
            foreach (var binding in operation.Stages.SelectMany(stage => stage.StructuredBuffers))
            {
                if (operation.ComputeBuffers?.TryGetValue(binding.Name, out var buffer) == true)
                {
                    if (!writtenBuffers.Contains(buffer))
                    {
                        throw new InvalidDataException($"Compute buffer '{binding.Name}' has no earlier writer in this preview.");
                    }
                }
                else if (operation is ShaderPreviewDispatch)
                {
                    throw new InvalidDataException($"No input buffer is bound for '{binding.Name}'.");
                }
            }
        }

        void PrepareTexture(string name, ShaderPreviewTextureDimension dimension)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool cube = dimension == ShaderPreviewTextureDimension.Cube;
            bool image = dimension == ShaderPreviewTextureDimension.Texture2D;
            if (sceneCameraTextures && pipelineProvider.Kind == RenderPipelineKind.Hdrp && name == CameraDepthTexture)
            {
                // TEXTURE2D_X can be a single-slice texture array even in a mono player.
                if (!image && dimension != ShaderPreviewTextureDimension.Texture2DArray)
                    throw new NotSupportedException($"HDRP camera depth cannot bind to a {dimension} texture.");
                cameraTextures.Add(name);
                return;
            }
            if (cameraTextures.Contains(name) || ImageEffectPreview.ProvidesTexture(imageEffect, name) ||
                imageEffect == ImageEffectPass.TemporalAntialiasing && name == TemporalAntialiasingPreview.HistoryTexture)
            {
                var required = name == ImageEffectPreview.MainTexture && cameraPreview?.StereoLayout == ShaderPreviewStereoLayout.TextureArray
                    ? ShaderPreviewTextureDimension.Texture2DArray : ShaderPreviewTextureDimension.Texture2D;
                if (dimension != required)
                {
                    throw new InvalidDataException($"The preview's camera texture '{name}' requires a {required} binding.");
                }
                return;
            }
            if (captures.Contains(name))
            {
                if (!image)
                {
                    throw new InvalidDataException($"GrabPass texture '{name}' must be a 2D resource.");
                }
                return;
            }
            if (textures.TryGetValue(name, out var prepared))
            {
                if (prepared.Dimension != dimension)
                {
                    throw new InvalidDataException($"Conflicting texture dimensions for '{name}'.");
                }
                return;
            }
            bool hasBoundMaterialTexture = material != null && textureSlots.TryGetValue(name, out var boundSlot) && !boundSlot.m_Texture.IsNull;
            if (sceneCameraTextures && !isBuiltInPipeline && pipelineProvider.Kind != RenderPipelineKind.Hdrp && image && !hasBoundMaterialTexture &&
                (IsCameraDepthInput(name) || IsCameraColorInput(name, textureSlots, reader) || name == "_ColorPyramidTexture"))
            {
                cameraTextures.Add(name);
                return;
            }
            ShaderPreviewTexture? texture = null;
            if (hasBoundMaterialTexture && material != null && textureSlots.TryGetValue(name, out var slot))
            {
                if (IsRuntimeRenderTextureReference(slot.m_Texture, material.assetsFile, loadExternalSources, cancellationToken))
                {
                    // Runtime RenderTexture slots (ClassID 84/86) carry no static pixel data on disk.
                    // In Unity, an unrendered RenderTexture starts cleared to black rather than full-white;
                    // using a black opaque 2D fallback prevents emissive/display shaders from saturating
                    // high-gain HDR multipliers into harsh primary-color stripes while keeping the slot bound.
                    texture = dimension == ShaderPreviewTextureDimension.Texture2D
                        ? CreateSolidTexture([0, 0, 0, 255], 1)
                        : (reader.TextureDefaults.TryGetValue(name, out string? rtDeclared)
                            ? CreateDeclaredTexture(name, rtDeclared, dimension, linearColorSpace, pipelineProvider, sceneCameraTextures)
                            : SoftUniformDefaults.CreateDefaultTexture(name, dimension, PreviewAmbientLinear, sceneCameraTextures));
                    RecordFallbackNote($"Substituted neutral fallback texture for runtime RenderTexture slot '{name}'");
                }
                else
                {
                    try
                    {
                        var asset = Resolve(material.assetsFile, slot.m_Texture);
                        if ((reader.Name is "GUI/Text Shader" or "Font") && image && name == "_MainTex" &&
                            asset is Texture2D { m_Width: 0, m_Height: 0, image_data.Size: 0 } atlas)
                        {
                            try
                            {
                                var font = DynamicFontMaterialPreview.FindOwner(material, atlas, resolveAsset, cancellationToken);
                                texture = DynamicFontMaterialPreview.CreateSample(font);
                                sampleFontName = font.m_Name;
                                geometry = ShaderPreviewGeometry.Plane;
                            }
                            catch (Exception fontEx) when (fontEx is InvalidDataException or NotSupportedException or IOException)
                            {
                                texture = CreateSolidTexture([255, 255, 255, 255], 1);
                                RecordFallbackNote($"Dynamic font atlas '{atlas.m_Name}' has no baked pixels; bound neutral fallback texture");
                            }
                        }
                        else
                        {
                            texture = ReadTexture(asset, dimension, linearColorSpace: linearColorSpace, cache: cache);
                        }
                    }
                    catch (Exception ex) when (sceneCameraTextures && ex is IOException or InvalidDataException or NotSupportedException)
                    {
                        throw new Scene3DMaterialTextureException(
                            $"Material '{material.m_Name}', texture '{name}' (FileID {slot.m_Texture.m_FileID}, PathID {slot.m_Texture.m_PathID}): {ex.Message}", ex);
                    }
                    catch (Exception ex) when (pipelineProvider.Kind != RenderPipelineKind.Hdrp
                        && ex is NotSupportedException or InvalidDataException
                        && (pipelineProvider.AllowSoftUniformFallbacks || !IsPrimaryColorTexture(name)))
                    {
                        Logger.Warning($"Material texture '{name}' could not be read for the shader view: {ex.Message}");
                        RecordFallbackNote($"Texture slot '{name}' could not be decoded; bound fallback default");
                    }
                }
            }
            bool useReversedZDefaults = sceneCameraTextures;
            if (texture != null)
            {
                // Resolved from material slot.
            }
            else if (cameraPreview?.CreateSceneTexture(name, dimension) is { } sceneTexture)
            {
                texture = sceneTexture;
            }
            else if (reader.TextureDefaults.TryGetValue(name, out string? declared))
            {
                texture = CreateDeclaredTexture(name, declared, dimension, linearColorSpace, pipelineProvider, useReversedZDefaults);
            }
            else if (pipelineProvider.TryProvideDefaultTexture(name, dimension, PreviewAmbientLinear, useReversedZDefaults) is { } pipelineTexture)
            {
                texture = pipelineTexture;
                if (image && name == "_GUIClipTexture")
                {
                    values.TryAdd("_Color", NumericsVector4.One);
                }
            }
            else if (image && imageEffect == ImageEffectPass.Bokeh && name == ImageEffectPreview.BokehAperture)
            {
                texture = material != null && textureSlots.TryGetValue(ImageEffectPreview.MainTexture, out var aperture) && !aperture.m_Texture.IsNull
                    ? ReadTexture(Resolve(material.assetsFile, aperture.m_Texture), dimension, linearColorSpace: false, cache: cache)
                    : ImageEffectPreview.CreateBokehAperture();
            }
            else if (pipelineProvider.Kind != RenderPipelineKind.Hdrp && (pipelineProvider.AllowSoftUniformFallbacks
                || sceneCameraTextures
                || (hasBoundMaterialTexture && !IsPrimaryColorTexture(name))))
            {
                texture = SoftUniformDefaults.CreateDefaultTexture(name, dimension, PreviewAmbientLinear, useReversedZDefaults);
                RecordFallbackNote($"Substituted neutral default texture for unbound slot '{name}'");
            }
            else
            {
                throw new NotSupportedException($"No material texture or scene resource is available for '{name}'.");
            }
            textures.Add(name, texture);
        }
    }

    private static bool IsPrimaryColorTexture(string name) =>
        name is "_MainTex" or "_BaseMap" or "_BaseColorMap" or "_BASE_COLOR_MAP" or "_Base_Color_Map"
            or "_Albedo" or "_AlbedoMap" or "_Diffuse" or "_DiffuseMap"
            or "_MainTexture" or "_BaseTexture" or "_Tex_Color" or "_Tex_ColorA_HairSpecMap"
            or "_ColorTex" or "_LeafTex" or "_LeavesMap" or "_FoliageMap";

    private static int GetSkyboxSide(LegacyShaderPreviewPass pass)
    {
        string[] faces = ["_FrontTex", "_BackTex", "_LeftTex", "_RightTex", "_UpTex", "_DownTex"];
        return Array.FindIndex(faces, face => pass.Fragment.Textures.Any(texture => texture.Name == face));
    }

    private static IEnumerable<(ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)> ExpandPasses(
        Shader? shader, ShaderPreviewReader reader, ShaderPreviewSubShader subShader, IRenderPipelineProvider pipelineProvider,
        Func<Shader, PPtr<Shader>, Shader> resolve, ShaderPreviewSceneCache cache, CancellationToken token)
    {
        var dependencies = new Dictionary<string, ShaderPreviewReader>(StringComparer.Ordinal);
        foreach (var pass in subShader.Passes)
        {
            token.ThrowIfCancellationRequested();
            if (pass.Type != PassType.Use)
            {
                yield return (reader, subShader, pass);
                continue;
            }
            if (shader == null)
            {
                throw new NotSupportedException($"UsePass '{pass.Name}' requires a serialized Shader asset.");
            }

            int separator = pass.Name.LastIndexOf('/');
            if (separator <= 0 || separator == pass.Name.Length - 1)
            {
                throw new InvalidDataException($"Invalid ShaderLab UsePass reference '{pass.Name}'.");
            }
            string shaderName = pass.Name[..separator];
            string passName = pass.Name[(separator + 1)..];
            if (!dependencies.TryGetValue(shaderName, out var referenced))
            {
                referenced = cache.GetOrAddReader(ResolveUsePassShader(shader, shaderName, resolve, token));
                dependencies.Add(shaderName, referenced);
            }
            var sourceSub = referenced.SubShaders.FirstOrDefault(sub => pipelineProvider.CanHandle(referenced, sub) &&
                sub.Passes.Any(p => p.HasGraphicsProgram && p.Name.Equals(passName, StringComparison.OrdinalIgnoreCase)))
                ?? referenced.SubShaders.FirstOrDefault(sub =>
                    sub.Passes.Any(p => p.HasGraphicsProgram && p.Name.Equals(passName, StringComparison.OrdinalIgnoreCase)));
            if (sourceSub == null)
            {
                throw new NotSupportedException($"UsePass '{pass.Name}' has no named D3D11 pass in its referenced shader.");
            }
            foreach (var candidate in sourceSub.Passes)
            {
                if (candidate.Type == PassType.Normal && candidate.Name.Equals(passName, StringComparison.OrdinalIgnoreCase))
                {
                    yield return (referenced, sourceSub, candidate);
                }
            }
        }
    }

    private static Shader ResolveUsePassShader(Shader shader, string shaderName,
        Func<Shader, PPtr<Shader>, Shader> resolve, CancellationToken token)
    {
        bool unity53 = shader.version is [5, 3, ..];
        string referencedName = UsePassShaderName(shaderName);
        Shader? match = null;
        foreach (var dependency in shader.m_Dependencies)
        {
            token.ThrowIfCancellationRequested();
            Shader linked;
            string actual;
            try
            {
                linked = resolve(shader, dependency);
                actual = ShaderPreviewReader.ReadName(linked);
            }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException or DecoderFallbackException)
            {
                continue;
            }
            if (!UsePassShaderName(actual).Equals(referencedName, StringComparison.Ordinal))
            {
                continue;
            }
            if (match != null && AssetHandle.BuildUniqueID(match.assetsFile, match.m_PathID) !=
                AssetHandle.BuildUniqueID(linked.assetsFile, linked.m_PathID))
            {
                throw new InvalidDataException($"UsePass shader '{shaderName}' resolves to multiple asset references.");
            }
            match = linked;
        }
        return match ?? throw new InvalidDataException($"UsePass shader '{shaderName}' could not be resolved from the shader dependencies.");

        string UsePassShaderName(string name) => unity53 ? Unity53ShaderPasses.UsePassShaderName(name) : name;
    }

    internal static NumericsVector4 BuildTextureScaleOffset(UnityTexEnv slot)
    {
        float scaleX = float.IsFinite(slot.m_Scale.X) && MathF.Abs(slot.m_Scale.X) > 1e-6f ? slot.m_Scale.X : 1f;
        float scaleY = float.IsFinite(slot.m_Scale.Y) && MathF.Abs(slot.m_Scale.Y) > 1e-6f ? slot.m_Scale.Y : 1f;
        float offsetX = float.IsFinite(slot.m_Offset.X) ? slot.m_Offset.X : 0f;
        float offsetY = float.IsFinite(slot.m_Offset.Y) ? slot.m_Offset.Y : 0f;
        return new NumericsVector4(scaleX, scaleY, offsetX, offsetY);
    }

    internal static void ConvertMaterialColorsToLinear(Shader? shader, Dictionary<string, NumericsVector4> values)
    {
        var props = shader?.m_ParsedForm?.m_PropInfo?.m_Props;
        if (props is null or { Length: 0 })
        {
            return;
        }

        const uint nonLinearExcludedFlags = (uint)(SerializedPropertyFlag.HDR | SerializedPropertyFlag.Gamma);
        for (int i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            if (prop.m_Type != SerializedPropertyType.Color)
            {
                continue;
            }
            if ((prop.m_Flags & nonLinearExcludedFlags) != 0)
            {
                continue;
            }
            if (prop.m_Attributes is { Length: > 0 } attrs && HasHdrOrGammaAttribute(attrs))
            {
                continue;
            }
            if (values.TryGetValue(prop.m_Name, out var srgb))
            {
                values[prop.m_Name] = new NumericsVector4(
                    SoftUniformDefaults.SrgbToLinear(srgb.X),
                    SoftUniformDefaults.SrgbToLinear(srgb.Y),
                    SoftUniformDefaults.SrgbToLinear(srgb.Z),
                    srgb.W);
            }
        }

        static bool HasHdrOrGammaAttribute(string[] attributes)
        {
            for (int i = 0; i < attributes.Length; i++)
            {
                string raw = attributes[i];
                if (raw.Equals("HDR", StringComparison.OrdinalIgnoreCase) ||
                    raw.Equals("Gamma", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    private static ShaderPreviewScene PrepareD3d12DxilCore(
        Shader shader,
        Material? material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        CancellationToken cancellationToken,
        IReadOnlyList<ShaderPreviewLight>? lights,
        ShaderPreviewSceneCache cache)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lights ??= PreviewLights;
        if (lights.Count == 0 || lights.Count > 8)
        {
            throw new ArgumentException("The preview scene requires between one and eight directional lights.", nameof(lights));
        }

        var extracted = MultiIrShaderExtractor.Extract(shader, ShaderCompilerPlatform.D3D12);
        var candidate = extracted.FirstOrDefault(p => p.Vertex != null && p.Fragment != null)
            ?? throw new NotSupportedException($"'{shader.DisplayName}' has no executable D3D12 vertex/pixel shader pass for Vulkan routing.");

        var vsStage = BuildMergedD3d12Stage(candidate.Vertex!, ShaderPreviewProgramKind.Vertex);
        var psStage = BuildMergedD3d12Stage(candidate.Fragment!, ShaderPreviewProgramKind.Pixel);

        var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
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
        if (material != null)
        {
            foreach (var (name, value) in material.m_SavedProperties.m_Floats)
                values[name] = new NumericsVector4(value, 0f, 0f, 0f);
            foreach (var (name, value) in material.m_SavedProperties.m_Ints)
                values[name] = new NumericsVector4(value, 0f, 0f, 0f);
            foreach (var (name, value) in material.m_SavedProperties.m_Colors)
                values[name] = new NumericsVector4(value.R, value.G, value.B, value.A);
            foreach (var (name, slot) in material.m_SavedProperties.m_TexEnvs)
                textureSlots[name] = slot;
        }
        foreach (string name in textureDefaults.Keys.Concat(textureSlots.Keys).Distinct(StringComparer.Ordinal))
        {
            values[name + "_ST"] = textureSlots.TryGetValue(name, out var slot)
                ? BuildTextureScaleOffset(slot)
                : new NumericsVector4(1f, 1f, 0f, 0f);
        }

        var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal);
        foreach (var binding in vsStage.Textures.Concat(psStage.Textures))
        {
            if (textures.ContainsKey(binding.Name)) continue;
            if (material != null && textureSlots.TryGetValue(binding.Name, out var slot) && !slot.m_Texture.IsNull)
            {
                var texAsset = ResolveReference(slot.m_Texture, material.assetsFile, loadExternalSources, resolveAsset, cancellationToken);
                textures[binding.Name] = ReadTexture(texAsset, binding.Dimension, linearColorSpace: false, cache: cache);
            }
            else
            {
                string defName = textureDefaults.GetValueOrDefault(binding.Name, "white");
                textures[binding.Name] = CreateDeclaredTexture(binding.Name, defName, binding.Dimension, linearColorSpace: false,
                    BuiltInRenderPipelineProvider.Instance, reversedZ: false);
            }
        }

        var pass = new LegacyShaderPreviewPass(
            shader.DisplayName,
            candidate.PassName,
            string.IsNullOrEmpty(candidate.LightMode) ? "Always" : candidate.LightMode,
            candidate.Keywords,
            new ShaderPreviewState(),
            vsStage,
            psStage);

        return new ShaderPreviewScene(
            shader.DisplayName,
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            [new ShaderPreviewDraw(pass, lights[0])],
            PreviewAmbientLinear,
            lights,
            values,
            textures,
            UnusedMaterialKeywords: [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true
        };
    }

    private static ShaderPreviewStage BuildMergedD3d12Stage(ExtractedShaderStageIr extracted, ShaderPreviewProgramKind expectedStage)
    {
        if (extracted.Format == ShaderIrFormat.Dxil)
        {
            var program = DxilProgramParser.Parse(extracted.Payload);
            if (program.Reflection.Stage != (DxbcShaderStage)expectedStage)
            {
                throw new InvalidDataException($"D3D12 DXIL stage ({program.Reflection.Stage}) does not match expected {expectedStage}.");
            }
            var reflected = program.Reflection.ToShaderPreviewStage(extracted.Payload, "main");
            return new ShaderPreviewStage(
                extracted.Payload,
                extracted.Buffers.Length > 0 ? extracted.Buffers : reflected.Buffers,
                extracted.Textures.Length > 0 ? extracted.Textures : reflected.Textures)
            {
                StructuredBuffers = extracted.StructuredBuffers.Length > 0 ? extracted.StructuredBuffers : reflected.StructuredBuffers,
                InlineSamplers = extracted.InlineSamplers.Length > 0 ? extracted.InlineSamplers : reflected.InlineSamplers,
                Uavs = extracted.Uavs.Length > 0 ? extracted.Uavs : reflected.Uavs,
                SpecializationConstants = extracted.SpecializationConstants,
                VertexChannels = extracted.VertexChannels,
                EntryPoint = "main"
            };
        }

        if (extracted.Format == ShaderIrFormat.Dxbc)
        {
            return new ShaderPreviewStage(extracted.Payload, extracted.Buffers, extracted.Textures)
            {
                StructuredBuffers = extracted.StructuredBuffers,
                InlineSamplers = extracted.InlineSamplers,
                Uavs = extracted.Uavs,
                SpecializationConstants = extracted.SpecializationConstants,
                VertexChannels = extracted.VertexChannels,
                EntryPoint = "main"
            };
        }

        throw new NotSupportedException($"Unsupported D3D12 shader IR format '{extracted.Format}'.");
    }
}

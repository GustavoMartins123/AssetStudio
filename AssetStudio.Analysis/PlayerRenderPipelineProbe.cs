using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

namespace AssetStudio.Analysis;

// Follow only the player settings, the chosen pipeline asset, its renderers and global settings.
internal static class PlayerRenderPipelineProbe
{
    internal static string Read(string dataDirectory, HashSet<string> signatureFiles, List<string> warnings) =>
        FormatLegacyLabel(ReadDescriptor(dataDirectory, signatureFiles, warnings));

    internal static string FormatLegacyLabel(RenderPipelineDescriptor descriptor)
    {
        return descriptor.Family switch
        {
            RenderPipelineFamily.BuiltIn => "Built-in",
            RenderPipelineFamily.Lwrp => PlayerRenderPipelineSettings.Lightweight,
            RenderPipelineFamily.Hdrp => PlayerRenderPipelineSettings.HighDefinition,
            RenderPipelineFamily.Urp => FormatUrpLegacyLabel(descriptor),
            RenderPipelineFamily.CustomSrp => string.IsNullOrWhiteSpace(descriptor.DisplayName)
                ? "Unknown"
                : descriptor.DisplayName,
            _ => "Unknown"
        };
    }

    private static string FormatUrpLegacyLabel(RenderPipelineDescriptor descriptor)
    {
        var activeRenderer = descriptor.Renderers.FirstOrDefault(r => r.Index == descriptor.DefaultRendererIndex)
            ?? (descriptor.Renderers.Count > 0 ? descriptor.Renderers[0] : null);
        if (activeRenderer == null || string.IsNullOrWhiteSpace(activeRenderer.Name))
            return PlayerRenderPipelineSettings.Universal;
        return $"{PlayerRenderPipelineSettings.Universal} · {activeRenderer.Name}";
    }

    internal static RenderPipelineDescriptor ReadDescriptor(
        string dataDirectory,
        HashSet<string> signatureFiles,
        List<string> warnings,
        BuildTarget? targetOverride = null,
        int? qualityLevelOverride = null)
    {
        var manager = new AssetsManager();
        using var fields = new PlayerBehaviourFields(manager.TypeTreeStore);
        var files = new Dictionary<string, SerializedFile>(StringComparer.OrdinalIgnoreCase);
        var opened = new Stack<IDisposable>();
        var traversedSignatures = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var diagnostics = new List<string>();
        var conflicts = new List<ResolvedPipelineConflict>();
        var renderers = new List<ResolvedRendererDescriptor>();
        var recoveredCustomFeatures = new List<string>();
        BundleFile? bundle = null;

        RenderPipelineFamily family = RenderPipelineFamily.Unknown;
        string displayName = "Unknown";
        string generation = string.Empty;
        RenderPathKind renderingPath = RenderPathKind.Unknown;
        string colorSpace = "Unknown";
        BuildTarget platform = targetOverride ?? BuildTarget.NoTarget;
        GraphicsTierLevel graphicsTier = GraphicsTierLevel.Tier3;
        int activeQualityIndex = 0;
        string activeQualityName = string.Empty;
        bool qualityOverrideActive = false;
        string? pipelineAssetName = null;
        string? pipelineScriptClassName = null;
        string? globalSettingsName = null;
        string? defaultVolumeProfileName = null;
        int defaultRendererIndex = 0;
        IReadOnlyList<ResolvedQualityLevelInfo> qualityLevels = Array.Empty<ResolvedQualityLevelInfo>();
        IReadOnlyList<ResolvedGraphicsTierInfo> graphicsTiers = Array.Empty<ResolvedGraphicsTierInfo>();

        void RecordSignature(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            signatureFiles.Add(path);
            traversedSignatures.Add(path);
        }

        void AddDiagnostic(string message)
        {
            diagnostics.Add(message);
            warnings.Add($"Render pipeline detection: {message}");
        }

        try
        {
            string ggmPath = Path.Combine(dataDirectory, "globalgamemanagers");
            string ggmAssetsPath = Path.Combine(dataDirectory, "globalgamemanagers.assets");
            string packedPath = Path.Combine(dataDirectory, "data.unity3d");

            bool hasUnpackedGgm = File.Exists(ggmPath);
            if (hasUnpackedGgm)
            {
                RecordSignature(ggmPath);
                if (File.Exists(ggmAssetsPath))
                    RecordSignature(ggmAssetsPath);
            }
            else if (File.Exists(packedPath))
            {
                RecordSignature(packedPath);
                var source = new FileReader(packedPath);
                opened.Push(source);
                bundle = new BundleFile(source, null, false, lazyBlockDecompression: true);
                opened.Push(bundle);
            }

            var player = Open("globalgamemanagers");
            var playerSnapshot = PlayerRenderPipelineSettings.ReadPlayerSettingsSnapshot(player);
            colorSpace = playerSnapshot.ActiveColorSpaceName;
            platform = targetOverride
                ?? (playerSnapshot.TargetPlatform != BuildTarget.NoTarget && playerSnapshot.TargetPlatform != BuildTarget.UnknownPlatform
                    ? playerSnapshot.TargetPlatform
                    : player.m_TargetPlatform);

            var graphicsSnapshot = PlayerRenderPipelineSettings.ReadGraphicsSettingsSnapshot(player, manager.TypeTreeStore, platform);
            var qualitySnapshot = PlayerRenderPipelineSettings.ReadQualitySettingsSnapshot(player, manager.TypeTreeStore, platform, qualityLevelOverride);

            activeQualityIndex = qualitySnapshot.ActiveQualityIndex;
            activeQualityName = qualitySnapshot.ActiveQualityName;
            qualityOverrideActive = qualitySnapshot.QualityOverrideActive;
            var mutableQualityLevels = qualitySnapshot.Levels.ToList();
            qualityLevels = mutableQualityLevels;

            if (qualityLevelOverride.HasValue
                && mutableQualityLevels.Count > 0
                && (qualityLevelOverride.Value < 0 || qualityLevelOverride.Value >= mutableQualityLevels.Count))
            {
                AddDiagnostic($"Requested quality level override {qualityLevelOverride.Value} is out of range (0..{mutableQualityLevels.Count - 1}); using level {activeQualityIndex}.");
            }

            graphicsTiers = graphicsSnapshot.Tiers;
            var selectedTier = SelectEffectiveTier(graphicsSnapshot.Tiers, platform);
            if (selectedTier != null)
            {
                graphicsTier = selectedTier.Tier;
            }

            var activeQualityPointer = qualitySnapshot.LevelPipelinePointers.Count > activeQualityIndex && activeQualityIndex >= 0
                ? qualitySnapshot.LevelPipelinePointers[activeQualityIndex]
                : null;
            var graphicsPointer = graphicsSnapshot.CustomRenderPipeline;

            PPtr<MonoBehaviour>? activePointer;
            if (player.version.Length > 0 && player.version[0] > 0
                && (player.version[0] < 2017 || (player.version[0] == 2017 && player.version.Length > 1 && player.version[1] < 1)))
            {
                activePointer = new PPtr<MonoBehaviour>(0, 0, player);
                qualityOverrideActive = false;
            }
            else if (qualitySnapshot.HasSerializedObject && activeQualityPointer is { IsNull: false })
            {
                activePointer = activeQualityPointer;
                qualityOverrideActive = true;
            }
            else if (graphicsSnapshot.HasSerializedObject && graphicsPointer != null)
            {
                activePointer = graphicsPointer;
                qualityOverrideActive = false;
            }
            else if (qualitySnapshot.HasSerializedObject && activeQualityPointer is { IsNull: true } && !graphicsSnapshot.HasSerializedObject)
            {
                activePointer = null;
            }
            else
            {
                activePointer = PlayerRenderPipelineSettings.ReadActivePipeline(player, manager.TypeTreeStore);
            }

            if (activePointer == null)
                throw new InvalidDataException($"Unrecognized pipeline settings in Unity {player.unityVersion}.");

            if (qualityOverrideActive && graphicsPointer != null && !graphicsPointer.IsNull && activeQualityPointer != null
                && (graphicsPointer.m_FileID != activeQualityPointer.m_FileID || graphicsPointer.m_PathID != activeQualityPointer.m_PathID))
            {
                string chosen = string.IsNullOrWhiteSpace(activeQualityName)
                    ? $"QualitySettings[{activeQualityIndex}]"
                    : $"QualitySettings[{activeQualityIndex}] ({activeQualityName})";
                conflicts.Add(new ResolvedPipelineConflict(
                    Category: "QualityPipelineOverride",
                    Message: $"Active quality level '{chosen}' overrides GraphicsSettings.m_CustomRenderPipeline with a different render pipeline asset.",
                    ChosenSource: chosen,
                    IgnoredSource: "GraphicsSettings"));
            }

            if (activePointer.IsNull)
            {
                family = RenderPipelineFamily.BuiltIn;
                displayName = "Built-in";
                renderingPath = selectedTier != null && selectedTier.RenderingPath != RenderPathKind.Unknown
                    ? selectedTier.RenderingPath
                    : RenderPathKind.Forward;
                if (graphicsSnapshot.HasBuiltInDeferredShader)
                {
                    diagnostics.Add("Built-in deferred shaders are enabled in GraphicsSettings.");
                }
            }
            else
            {
                var asset = Resolve(player, activePointer);
                pipelineAssetName = asset.m_Name;
                var script = Resolve(asset.assetsFile, asset.m_Script);
                pipelineScriptClassName = FormatScriptFullName(script);
                displayName = PlayerRenderPipelineSettings.PipelineName(script);
                family = ClassifyFamily(script);
                generation = DetectGenerationFromUnityVersion(player.version, family);

                if (qualityOverrideActive && activeQualityIndex >= 0 && activeQualityIndex < mutableQualityLevels.Count)
                {
                    mutableQualityLevels[activeQualityIndex] = mutableQualityLevels[activeQualityIndex] with
                    {
                        CustomRenderPipelineName = string.IsNullOrWhiteSpace(pipelineAssetName) ? displayName : pipelineAssetName
                    };
                }

                // Resolve global settings file eagerly so it participates in signature tracking and metadata inspection.
                var globalPtr = FindGlobalSettingsPointer(graphicsSnapshot, family);
                MonoBehaviour? globalAsset = null;
                MonoScript? globalScript = null;
                if (globalPtr != null && !globalPtr.IsNull)
                {
                    if (TryResolve(player, globalPtr, out globalAsset) && globalAsset != null)
                    {
                        globalSettingsName = string.IsNullOrWhiteSpace(globalAsset.m_Name) ? null : globalAsset.m_Name;
                        TryResolve(globalAsset.assetsFile, globalAsset.m_Script, out globalScript);
                    }
                    else
                    {
                        AddDiagnostic($"Could not resolve global settings asset ({globalPtr.m_FileID}:{globalPtr.m_PathID}).");
                    }
                }

                switch (family)
                {
                    case RenderPipelineFamily.Urp:
                        ResolveUrp(
                            asset,
                            script,
                            globalAsset,
                            globalScript,
                            player.version,
                            ref generation,
                            ref defaultRendererIndex,
                            ref renderingPath,
                            ref defaultVolumeProfileName);
                        break;

                    case RenderPipelineFamily.Lwrp:
                        ResolveLwrp(
                            asset,
                            script,
                            player.version,
                            ref generation,
                            ref defaultRendererIndex,
                            ref renderingPath);
                        break;

                    case RenderPipelineFamily.Hdrp:
                        ResolveHdrp(
                            asset,
                            script,
                            globalAsset,
                            globalScript,
                            player.version,
                            ref generation,
                            ref renderingPath,
                            ref defaultVolumeProfileName);
                        break;

                    case RenderPipelineFamily.CustomSrp:
                        ResolveCustomSrp(
                            asset,
                            script,
                            ref renderingPath,
                            ref defaultRendererIndex);
                        break;
                }
            }

            InspectCompetingQualityLevels(
                player,
                qualitySnapshot,
                mutableQualityLevels,
                activeQualityIndex,
                activeQualityName,
                family,
                qualityOverrideActive,
                graphicsPointer);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException
            or ArgumentException or OverflowException or AssemblyResolutionException)
        {
            AddDiagnostic(e.Message);
        }
        finally
        {
            while (opened.TryPop(out var stream)) stream.Dispose();
            manager.Clear(resetSharedState: false);
        }

        return new RenderPipelineDescriptor
        {
            Family = family,
            DisplayName = displayName,
            Generation = generation,
            RenderingPath = renderingPath,
            ColorSpace = colorSpace,
            Platform = platform,
            GraphicsTier = graphicsTier,
            ActiveQualityLevelIndex = activeQualityIndex,
            ActiveQualityLevelName = activeQualityName,
            QualityOverrideActive = qualityOverrideActive,
            PipelineAssetName = pipelineAssetName,
            PipelineScriptClassName = pipelineScriptClassName,
            GlobalSettingsName = globalSettingsName,
            DefaultVolumeProfileName = defaultVolumeProfileName,
            DefaultRendererIndex = defaultRendererIndex,
            Renderers = renderers,
            QualityLevels = qualityLevels,
            GraphicsTiers = graphicsTiers,
            RecoveredCustomFeatures = recoveredCustomFeatures,
            Conflicts = conflicts,
            Diagnostics = diagnostics,
            SignatureFiles = traversedSignatures.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToList()
        };

        void ResolveUrp(
            MonoBehaviour asset,
            MonoScript script,
            MonoBehaviour? globalAsset,
            MonoScript? globalScript,
            int[] unityVersion,
            ref string gen,
            ref int defaultIdx,
            ref RenderPathKind path,
            ref string? volumeProfileName)
        {
            string oldHash = Convert.ToHexString(asset.serializedType?.m_OldTypeHash ?? []);
            if (oldHash == PlayerRenderPipelineSettings.Urp14PipelineAssetTypeHash)
            {
                gen = "14";
            }

            PPtr<MonoBehaviour>[] rendererPtrs = [];
            PPtr<MonoBehaviour>? volumeProfilePtr = null;
            SerializedFile? volumeProfileOwner = null;
            SettingProvenance assetProvenance = SettingProvenance.Default;

            if (TryReadFields(fields, asset, script, out var assetFields) && assetFields != null)
            {
                assetProvenance = SettingProvenance.SerializedProven;
                if (assetFields.Contains("m_RendererDataList") && assetFields["m_RendererDataList"] is IList urpRendererList)
                {
                    if (urpRendererList.Count > 0)
                    {
                        (rendererPtrs, defaultIdx) = PlayerRenderPipelineSettings.ReadRendererList(asset, assetFields);
                    }
                    else
                    {
                        rendererPtrs = [];
                        defaultIdx = 0;
                        AddDiagnostic($"URP pipeline asset '{asset.m_Name}' has an empty renderer list; defaulting path to Forward.");
                    }
                }
                else if (assetFields.Contains("m_RendererData") && assetFields["m_RendererData"] is IDictionary singleDict
                    && singleDict["m_FileID"] is int sf && singleDict["m_PathID"] is long sp)
                {
                    var single = new PPtr<MonoBehaviour>(sf, sp, asset.assetsFile);
                    rendererPtrs = single.IsNull ? [] : [single];
                    defaultIdx = 0;
                }

                if (assetFields.Contains("m_VolumeProfile") && assetFields["m_VolumeProfile"] is IDictionary vpDict
                    && vpDict["m_FileID"] is int vf && vpDict["m_PathID"] is long vpId)
                {
                    var ptr = new PPtr<MonoBehaviour>(vf, vpId, asset.assetsFile);
                    if (!ptr.IsNull)
                    {
                        volumeProfilePtr = ptr;
                        volumeProfileOwner = asset.assetsFile;
                    }
                }
                if (assetFields.Contains("k_AssetVersion") && assetFields["k_AssetVersion"] is int kv)
                {
                    gen = MapUrpAssetVersionToGeneration(kv, unityVersion, gen);
                }
            }
            else if (PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(asset, script, out var stripped))
            {
                assetProvenance = SettingProvenance.SerializedProven;
                rendererPtrs = stripped.Renderers;
                defaultIdx = stripped.DefaultRendererIndex;
                volumeProfilePtr = stripped.DefaultVolumeProfile;
                if (volumeProfilePtr != null)
                    volumeProfileOwner = asset.assetsFile;
            }
            else
            {
                AddDiagnostic($"Could not decode URP pipeline asset '{asset.m_Name}'; schema and stripped layout were unavailable.");
            }

            if (volumeProfilePtr == null && globalAsset != null)
            {
                if (globalScript != null && TryReadFields(fields, globalAsset, globalScript, out var gFields) && gFields != null)
                {
                    volumeProfilePtr = FindDefaultVolumeProfileInGlobalFields(gFields, globalAsset.assetsFile);
                    if (volumeProfilePtr != null)
                        volumeProfileOwner = globalAsset.assetsFile;
                }
                else if (PlayerRenderPipelineSettings.TryReadStrippedUrpGlobalSettingsDefaultProfile(globalAsset, globalScript, out var strippedProfilePtr))
                {
                    volumeProfilePtr = strippedProfilePtr;
                    volumeProfileOwner = globalAsset.assetsFile;
                }
            }

            if (volumeProfilePtr != null && !volumeProfilePtr.IsNull && volumeProfileOwner != null)
            {
                if (TryResolve(volumeProfileOwner, volumeProfilePtr, out var vpObj) && vpObj != null)
                {
                    volumeProfileName = string.IsNullOrWhiteSpace(vpObj.m_Name) ? null : vpObj.m_Name;
                }
            }

            for (int i = 0; i < rendererPtrs.Length; i++)
            {
                var ptr = rendererPtrs[i];
                if (ptr.IsNull) continue;
                if (!TryResolve(asset.assetsFile, ptr, out var rendererAsset) || rendererAsset == null)
                {
                    AddDiagnostic($"Missing URP renderer asset at index {i} ({ptr.m_FileID}:{ptr.m_PathID}).");
                    continue;
                }
                if (!TryResolve(rendererAsset.assetsFile, rendererAsset.m_Script, out var rendererScript) || rendererScript == null)
                {
                    AddDiagnostic($"Missing MonoScript for URP renderer '{rendererAsset.m_Name}' at index {i}.");
                    continue;
                }

                renderers.Add(InspectRenderer(i, rendererAsset, rendererScript, assetProvenance));
            }

            if (renderers.Count > 0)
            {
                if ((uint)defaultIdx >= (uint)rendererPtrs.Length)
                {
                    AddDiagnostic($"Default renderer index {defaultIdx} is out of range for {rendererPtrs.Length} renderer(s); using first resolved renderer.");
                    defaultIdx = renderers[0].Index;
                }
                int targetDefaultIdx = defaultIdx;
                var activeRenderer = renderers.FirstOrDefault(r => r.Index == targetDefaultIdx) ?? renderers[0];
                path = activeRenderer.RenderingPath;
            }
            else
            {
                path = RenderPathKind.Forward;
            }
        }

        void ResolveLwrp(
            MonoBehaviour asset,
            MonoScript script,
            int[] unityVersion,
            ref string gen,
            ref int defaultIdx,
            ref RenderPathKind path)
        {
            PPtr<MonoBehaviour>[] rendererPtrs = [];
            SettingProvenance assetProvenance = SettingProvenance.Default;

            if (TryReadFields(fields, asset, script, out var assetFields) && assetFields != null)
            {
                assetProvenance = SettingProvenance.SerializedProven;
                if (assetFields.Contains("m_RendererDataList") && assetFields["m_RendererDataList"] is IList lwrpRendererList)
                {
                    if (lwrpRendererList.Count > 0)
                    {
                        (rendererPtrs, defaultIdx) = PlayerRenderPipelineSettings.ReadRendererList(asset, assetFields);
                    }
                    else
                    {
                        rendererPtrs = [];
                        defaultIdx = 0;
                    }
                }
                else if (assetFields.Contains("m_RendererData") && assetFields["m_RendererData"] is IDictionary singleDict
                    && singleDict["m_FileID"] is int sf && singleDict["m_PathID"] is long sp)
                {
                    var single = new PPtr<MonoBehaviour>(sf, sp, asset.assetsFile);
                    rendererPtrs = single.IsNull ? [] : [single];
                    defaultIdx = 0;
                }
                if (assetFields.Contains("k_AssetVersion") && assetFields["k_AssetVersion"] is int kv && kv > 0)
                {
                    gen = kv.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            else if (PlayerRenderPipelineSettings.TryReadStrippedLightweightPipeline(asset, script, out var stripped))
            {
                assetProvenance = SettingProvenance.SerializedProven;
                rendererPtrs = stripped.Renderers;
                defaultIdx = stripped.DefaultRendererIndex;
                if (stripped.AssetVersion > 0)
                {
                    gen = stripped.AssetVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
            }

            for (int i = 0; i < rendererPtrs.Length; i++)
            {
                var ptr = rendererPtrs[i];
                if (ptr.IsNull) continue;
                if (!TryResolve(asset.assetsFile, ptr, out var rendererAsset) || rendererAsset == null)
                {
                    AddDiagnostic($"Missing LWRP renderer asset at index {i} ({ptr.m_FileID}:{ptr.m_PathID}).");
                    continue;
                }
                if (!TryResolve(rendererAsset.assetsFile, rendererAsset.m_Script, out var rendererScript) || rendererScript == null)
                {
                    AddDiagnostic($"Missing MonoScript for LWRP renderer '{rendererAsset.m_Name}' at index {i}.");
                    continue;
                }

                renderers.Add(InspectRenderer(i, rendererAsset, rendererScript, assetProvenance));
            }

            int targetDefaultIdx = defaultIdx;
            var activeRenderer = renderers.FirstOrDefault(r => r.Index == targetDefaultIdx) ?? (renderers.Count > 0 ? renderers[0] : null);
            path = activeRenderer != null && activeRenderer.Is2D ? RenderPathKind.Renderer2D : RenderPathKind.Forward;
            if (string.IsNullOrEmpty(gen))
            {
                gen = DetectGenerationFromUnityVersion(unityVersion, RenderPipelineFamily.Lwrp);
            }
        }

        void ResolveHdrp(
            MonoBehaviour asset,
            MonoScript script,
            MonoBehaviour? globalAsset,
            MonoScript? globalScript,
            int[] unityVersion,
            ref string gen,
            ref RenderPathKind path,
            ref string? volumeProfileName)
        {
            TryReadFields(fields, asset, script, out var assetFields);
            PPtr<MonoBehaviour>? vpPtr = null;
            SerializedFile? vpOwner = null;

            if (PlayerRenderPipelineSettings.TryReadStrippedHdrpAssetSummary(asset, script, assetFields, out var summary))
            {
                if (!string.IsNullOrWhiteSpace(summary.Generation))
                    gen = summary.Generation;
                path = RenderPathKindMapping.FromHdrpSupportedLitShaderMode(summary.SupportedLitShaderMode);
                vpPtr = summary.DefaultVolumeProfile;
                if (vpPtr != null)
                    vpOwner = asset.assetsFile;
            }
            else
            {
                path = RenderPathKind.Both;
                if (string.IsNullOrEmpty(gen))
                    gen = DetectGenerationFromUnityVersion(unityVersion, RenderPipelineFamily.Hdrp);
                diagnostics.Add($"Could not read exact HDRP asset mode for '{asset.m_Name}'; defaulted path to Both.");
            }

            if (vpPtr == null && globalAsset != null && globalScript != null
                && TryReadFields(fields, globalAsset, globalScript, out var globalFields) && globalFields != null)
            {
                vpPtr = FindDefaultVolumeProfileInGlobalFields(globalFields, globalAsset.assetsFile);
                if (vpPtr != null)
                    vpOwner = globalAsset.assetsFile;
            }

            if (vpPtr != null && !vpPtr.IsNull && vpOwner != null)
            {
                if (TryResolve(vpOwner, vpPtr, out var vpObj) && vpObj != null)
                {
                    volumeProfileName = string.IsNullOrWhiteSpace(vpObj.m_Name) ? null : vpObj.m_Name;
                }
            }
        }

        void ResolveCustomSrp(
            MonoBehaviour asset,
            MonoScript script,
            ref RenderPathKind path,
            ref int defaultIdx)
        {
            if (!PlayerRenderPipelineSettings.TryRecoverCustomSrpSummary(asset, fields, script, out var custom))
            {
                path = RenderPathKind.Custom;
                return;
            }

            path = custom.RenderingPath;
            foreach (var feature in custom.RecoveredFeatures)
            {
                if (!recoveredCustomFeatures.Contains(feature, StringComparer.Ordinal))
                    recoveredCustomFeatures.Add(feature);
            }

            for (int i = 0; i < custom.RendererPointers.Count; i++)
            {
                var ptr = custom.RendererPointers[i];
                if (ptr.IsNull) continue;
                if (!TryResolve(asset.assetsFile, ptr, out var rendererAsset) || rendererAsset == null)
                    continue;
                if (!TryResolve(rendererAsset.assetsFile, rendererAsset.m_Script, out var rendererScript) || rendererScript == null)
                    continue;

                renderers.Add(new ResolvedRendererDescriptor(
                    Index: i,
                    Name: PlayerRenderPipelineSettings.RendererName(rendererScript),
                    ScriptClassName: FormatScriptFullName(rendererScript),
                    RenderingPath: custom.RenderingPath,
                    Is2D: false,
                    DecalsEnabled: false,
                    DecalTechnique: 0,
                    SsaoEnabled: false,
                    AccurateGbufferNormals: false,
                    IntermediateTextureMode: false,
                    FeatureClassNames: custom.RecoveredFeatures,
                    Provenance: custom.Provenance));
            }

            defaultIdx = 0;
        }

        ResolvedRendererDescriptor InspectRenderer(
            int index,
            MonoBehaviour rendererAsset,
            MonoScript rendererScript,
            SettingProvenance fallbackProvenance)
        {
            string rendererDisplayName = PlayerRenderPipelineSettings.RendererName(rendererScript);
            bool is2D = string.Equals(rendererScript.m_ClassName, "Renderer2DData", StringComparison.Ordinal);
            int renderingMode = 0;
            bool accurateGbufferNormals = false;
            bool intermediateTextureMode = false;
            PPtr<MonoBehaviour>[] featurePtrs = [];
            SettingProvenance rendererProvenance = fallbackProvenance;

            if (TryReadFields(fields, rendererAsset, rendererScript, out var rFields) && rFields != null)
            {
                rendererProvenance = SettingProvenance.SerializedProven;
                if (!is2D && rFields.Contains("m_RenderingMode") && rFields["m_RenderingMode"] is int mode)
                    renderingMode = mode;
                if (TryReadBoolField(rFields, "m_AccurateGbufferNormals", out bool agn))
                    accurateGbufferNormals = agn;
                if (TryReadBoolField(rFields, "m_IntermediateTextureMode", out bool itmBool))
                    intermediateTextureMode = itmBool;

                if (rFields.Contains("m_RendererFeatures") && rFields["m_RendererFeatures"] is IList featList)
                {
                    var parsed = new List<PPtr<MonoBehaviour>>(featList.Count);
                    for (int f = 0; f < featList.Count; f++)
                    {
                        if (featList[f] is IDictionary fp && fp["m_FileID"] is int ff && fp["m_PathID"] is long fpid)
                            parsed.Add(new PPtr<MonoBehaviour>(ff, fpid, rendererAsset.assetsFile));
                    }
                    featurePtrs = parsed.ToArray();
                }
            }
            else if (PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererDetails(rendererAsset, rendererScript, out var details))
            {
                rendererProvenance = SettingProvenance.SerializedProven;
                renderingMode = details.RenderingMode;
                featurePtrs = details.RendererFeatures;
                accurateGbufferNormals = details.AccurateGbufferNormals;
                intermediateTextureMode = details.IntermediateTextureMode;
                is2D = is2D || details.Is2D;
            }

            var featureClassNames = new List<string>(featurePtrs.Length);
            bool decalsEnabled = false;
            int decalTechnique = 0;
            bool ssaoEnabled = false;

            for (int f = 0; f < featurePtrs.Length; f++)
            {
                var fPtr = featurePtrs[f];
                if (fPtr.IsNull) continue;
                if (!TryResolve(rendererAsset.assetsFile, fPtr, out var featAsset) || featAsset == null)
                    continue;
                if (!TryResolve(featAsset.assetsFile, featAsset.m_Script, out var featScript) || featScript == null)
                    continue;

                if (!string.IsNullOrWhiteSpace(featScript.m_ClassName))
                    featureClassNames.Add(featScript.m_ClassName);

                if (featScript is { m_Namespace: PlayerRenderPipelineSettings.UniversalNamespace, m_ClassName: "DecalRendererFeature" })
                {
                    if (TryReadFields(fields, featAsset, featScript, out var dFields) && dFields != null)
                    {
                        if (TryReadBoolField(dFields, "m_Active", out bool active))
                            decalsEnabled = decalsEnabled || active;
                        if (dFields.Contains("m_Settings") && dFields["m_Settings"] is IDictionary settingsDict
                            && settingsDict.Contains("technique") && settingsDict["technique"] is int tech)
                        {
                            decalTechnique = tech;
                        }
                    }
                    else if (PlayerRenderPipelineSettings.TryReadStrippedUrpDecalRendererFeature(featAsset, featScript, out var decalData))
                    {
                        decalsEnabled = decalsEnabled || decalData.Active;
                        decalTechnique = decalData.Technique;
                    }
                }
                else if (featScript is { m_Namespace: PlayerRenderPipelineSettings.UniversalNamespace, m_ClassName: "ScreenSpaceAmbientOcclusion" })
                {
                    if (TryReadFields(fields, featAsset, featScript, out var sFields) && sFields != null)
                    {
                        if (TryReadBoolField(sFields, "m_Active", out bool active))
                            ssaoEnabled = ssaoEnabled || active;
                    }
                    else if (PlayerRenderPipelineSettings.TryReadStrippedUrpSsaoFeature(featAsset, featScript, out var ssaoData))
                    {
                        ssaoEnabled = ssaoEnabled || ssaoData.Active;
                    }
                }
            }

            var rendererPath = is2D
                ? RenderPathKind.Renderer2D
                : RenderPathKindMapping.FromUrpRenderingMode(renderingMode);

            return new ResolvedRendererDescriptor(
                Index: index,
                Name: rendererDisplayName,
                ScriptClassName: FormatScriptFullName(rendererScript),
                RenderingPath: rendererPath,
                Is2D: is2D,
                DecalsEnabled: decalsEnabled,
                DecalTechnique: decalTechnique,
                SsaoEnabled: ssaoEnabled,
                AccurateGbufferNormals: accurateGbufferNormals,
                IntermediateTextureMode: intermediateTextureMode,
                FeatureClassNames: featureClassNames,
                Provenance: rendererProvenance);
        }

        void InspectCompetingQualityLevels(
            SerializedFile player,
            PlayerRenderPipelineSettings.QualitySettingsSnapshot qSnapshot,
            List<ResolvedQualityLevelInfo> levels,
            int activeIdx,
            string activeName,
            RenderPipelineFamily activeFamily,
            bool isQualityOverride,
            PPtr<MonoBehaviour>? gfxPointer)
        {
            if (activeFamily == RenderPipelineFamily.Unknown || qSnapshot.LevelPipelinePointers.Count == 0)
                return;

            string activeSource = isQualityOverride
                ? (string.IsNullOrWhiteSpace(activeName) ? $"QualitySettings[{activeIdx}]" : $"QualitySettings[{activeIdx}] ({activeName})")
                : "GraphicsSettings";

            for (int i = 0; i < qSnapshot.LevelPipelinePointers.Count && i < levels.Count; i++)
            {
                if (i == activeIdx) continue;
                var ptr = qSnapshot.LevelPipelinePointers[i];
                if (ptr.IsNull)
                {
                    // Inactive quality level falls back to GraphicsSettings; detect if GraphicsSettings is a different family.
                    if (isQualityOverride && gfxPointer != null)
                    {
                        var gfxFamily = gfxPointer.IsNull
                            ? RenderPipelineFamily.BuiltIn
                            : TryResolveFamily(player, gfxPointer, out _);
                        if (gfxFamily != RenderPipelineFamily.Unknown && gfxFamily != activeFamily)
                        {
                            conflicts.Add(new ResolvedPipelineConflict(
                                Category: "CompetingQualityPipeline",
                                Message: $"Quality level '{levels[i].Name}' (index {i}) falls back to {gfxFamily} while active level uses {activeFamily}.",
                                ChosenSource: activeSource,
                                IgnoredSource: $"QualitySettings[{i}] ({levels[i].Name})"));
                        }
                    }
                    continue;
                }

                var levelFamily = TryResolveFamily(player, ptr, out var levelName);
                if (!string.IsNullOrWhiteSpace(levelName))
                {
                    levels[i] = levels[i] with { CustomRenderPipelineName = levelName };
                }

                if (levelFamily != RenderPipelineFamily.Unknown && levelFamily != activeFamily)
                {
                    conflicts.Add(new ResolvedPipelineConflict(
                        Category: "CompetingQualityPipeline",
                        Message: $"Quality level '{levels[i].Name}' (index {i}) references {levelFamily} ('{levelName}') while active level uses {activeFamily}.",
                        ChosenSource: activeSource,
                        IgnoredSource: $"QualitySettings[{i}] ({levels[i].Name})"));
                }
            }
        }

        RenderPipelineFamily TryResolveFamily(SerializedFile owner, PPtr<MonoBehaviour> pointer, out string? label)
        {
            label = null;
            if (!TryResolve(owner, pointer, out var otherAsset) || otherAsset == null)
                return RenderPipelineFamily.Unknown;
            if (!TryResolve(otherAsset.assetsFile, otherAsset.m_Script, out var otherScript) || otherScript == null)
            {
                label = string.IsNullOrWhiteSpace(otherAsset.m_Name) ? null : otherAsset.m_Name;
                return RenderPipelineFamily.Unknown;
            }
            label = string.IsNullOrWhiteSpace(otherAsset.m_Name)
                ? PlayerRenderPipelineSettings.PipelineName(otherScript)
                : otherAsset.m_Name;
            return ClassifyFamily(otherScript);
        }

        SerializedFile Open(string name)
        {
            if (files.TryGetValue(name, out var file)) return file;
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0)
                throw new InvalidDataException($"Invalid player settings dependency '{name}'.");
            string path = Path.Combine(dataDirectory, name);
            FileReader reader;
            if (bundle != null)
            {
                var entry = bundle.fileList.FirstOrDefault(f => string.Equals(f.fileName, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"Missing '{name}' in data.unity3d.");
                reader = new FileReader(path, entry.stream);
            }
            else
            {
                RecordSignature(path);
                reader = new FileReader(path);
            }
            opened.Push(reader);
            if (reader.FileType != FileType.AssetsFile)
                throw new InvalidDataException($"'{name}' is not readable as a Unity serialized file.");
            file = new SerializedFile(reader, manager);
            files.Add(name, file);
            return file;
        }

        T Resolve<T>(SerializedFile owner, PPtr<T> pointer) where T : AssetStudio.Object
        {
            if (pointer.m_FileID < 0 || pointer.m_FileID > owner.m_Externals.Count || pointer.IsNull)
                throw new InvalidDataException($"Invalid {typeof(T).Name} reference in '{owner.fileName}'.");
            var target = pointer.m_FileID == 0 ? owner : Open(owner.m_Externals[pointer.m_FileID - 1].fileName);
            if (!target.ObjectInfoDic.TryGetValue(pointer.m_PathID, out var info) ||
                AssetsManager.CreateObjectFromReader(new ObjectReader(target.reader, target, info)) is not T value)
                throw new InvalidDataException($"Missing {typeof(T).Name} at '{target.fileName}' #{pointer.m_PathID}.");
            return value;
        }

        bool TryResolve<T>(SerializedFile owner, PPtr<T> pointer, out T? value) where T : AssetStudio.Object
        {
            value = null;
            if (pointer.m_FileID < 0 || pointer.m_FileID > (owner.m_Externals?.Count ?? 0) || pointer.IsNull)
                return false;
            try
            {
                var target = pointer.m_FileID == 0 ? owner : Open(owner.m_Externals![pointer.m_FileID - 1].fileName);
                if (!target.ObjectInfoDic.TryGetValue(pointer.m_PathID, out var info))
                    return false;
                using var stream = target.reader.Clone();
                value = AssetsManager.CreateObjectFromReader(new ObjectReader(stream, target, info)) as T;
                return value != null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException
                or ArgumentException or OverflowException)
            {
                return false;
            }
        }
    }

    private static bool TryReadBoolField(IDictionary fields, string key, out bool value)
    {
        value = false;
        if (!fields.Contains(key))
            return false;
        switch (fields[key])
        {
            case bool b:
                value = b;
                return true;
            case byte u8:
                value = u8 != 0;
                return true;
            case sbyte s8:
                value = s8 != 0;
                return true;
            case int i32:
                value = i32 != 0;
                return true;
            case uint u32:
                value = u32 != 0;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadFields(PlayerBehaviourFields fields, MonoBehaviour behaviour, MonoScript script, out IDictionary? result)
    {
        try
        {
            result = fields.Read(behaviour, script);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or AssemblyResolutionException)
        {
            result = null;
            return false;
        }
    }

    private static RenderPipelineFamily ClassifyFamily(MonoScript script) => (script.m_Namespace, script.m_ClassName) switch
    {
        (PlayerRenderPipelineSettings.UniversalNamespace, "UniversalRenderPipelineAsset") => RenderPipelineFamily.Urp,
        ("UnityEngine.Rendering.HighDefinition" or "UnityEngine.Experimental.Rendering.HDPipeline", "HDRenderPipelineAsset") => RenderPipelineFamily.Hdrp,
        (PlayerRenderPipelineSettings.LwrpNamespace or PlayerRenderPipelineSettings.LegacyLwrpNamespace, "LightweightRenderPipelineAsset") => RenderPipelineFamily.Lwrp,
        _ => RenderPipelineFamily.CustomSrp
    };

    private static string FormatScriptFullName(MonoScript script) =>
        string.IsNullOrWhiteSpace(script.m_Namespace) ? script.m_ClassName : $"{script.m_Namespace}.{script.m_ClassName}";

    private static PPtr<MonoBehaviour>? FindGlobalSettingsPointer(
        PlayerRenderPipelineSettings.GraphicsSettingsSnapshot snapshot,
        RenderPipelineFamily family)
    {
        if (snapshot.CurrentGlobalSettings != null && !snapshot.CurrentGlobalSettings.IsNull)
            return snapshot.CurrentGlobalSettings;

        if (family == RenderPipelineFamily.Urp
            && snapshot.SrpDefaultSettings.TryGetValue(PlayerRenderPipelineSettings.UniversalPipelineType, out var urpPtr)
            && !urpPtr.IsNull)
        {
            return urpPtr;
        }

        if (family == RenderPipelineFamily.Hdrp)
        {
            if (snapshot.SrpDefaultSettings.TryGetValue("UnityEngine.Rendering.HighDefinition.HDRenderPipeline", out var hdrpPtr) && !hdrpPtr.IsNull)
                return hdrpPtr;
            if (snapshot.SrpDefaultSettings.TryGetValue("UnityEngine.Experimental.Rendering.HDPipeline.HDRenderPipeline", out var legacyHdrpPtr) && !legacyHdrpPtr.IsNull)
                return legacyHdrpPtr;
        }

        return null;
    }

    private static PPtr<MonoBehaviour>? FindDefaultVolumeProfileInGlobalFields(IDictionary globalFields, SerializedFile file)
    {
        if (globalFields.Contains("m_DefaultVolumeProfile") && globalFields["m_DefaultVolumeProfile"] is IDictionary direct
            && direct["m_FileID"] is int df && direct["m_PathID"] is long dp)
        {
            var ptr = new PPtr<MonoBehaviour>(df, dp, file);
            if (!ptr.IsNull) return ptr;
        }

        if (globalFields.Contains("references") && globalFields["references"] is IDictionary refs
            && refs.Contains("RefIds") && refs["RefIds"] is IList refIds)
        {
            for (int i = 0; i < refIds.Count; i++)
            {
                if (refIds[i] is not IDictionary entry
                    || entry["type"] is not IDictionary typeDict
                    || entry["data"] is not IDictionary data)
                {
                    continue;
                }

                string? cls = typeDict["class"] as string;
                if (cls is "URPDefaultVolumeProfileSettings" or "HDRPDefaultVolumeProfileSettings"
                    && data.Contains("m_VolumeProfile") && data["m_VolumeProfile"] is IDictionary vp
                    && vp["m_FileID"] is int vf && vp["m_PathID"] is long vpId)
                {
                    var ptr = new PPtr<MonoBehaviour>(vf, vpId, file);
                    if (!ptr.IsNull) return ptr;
                }
            }
        }

        return null;
    }

    private static ResolvedGraphicsTierInfo? SelectEffectiveTier(IReadOnlyList<ResolvedGraphicsTierInfo> tiers, BuildTarget platform) =>
        PlayerRenderPipelineSettings.SelectEffectiveTier(tiers, platform);

    private static string DetectGenerationFromUnityVersion(int[]? version, RenderPipelineFamily family)
    {
        int major = version is { Length: > 0 } ? version[0] : 0;
        int minor = version is { Length: > 1 } ? version[1] : 0;
        if (major <= 0) return string.Empty;

        return family switch
        {
            RenderPipelineFamily.Urp => major switch
            {
                >= 6000 => "17",
                2022 => minor >= 2 ? "14" : "13",
                2021 => "12",
                2020 => minor >= 2 ? "10" : "8",
                2019 => "7",
                _ => string.Empty
            },
            RenderPipelineFamily.Hdrp => major switch
            {
                >= 6000 => "17",
                2022 => minor >= 2 ? "14" : "13",
                2021 => "12",
                2020 => minor >= 2 ? "10" : "8",
                2019 => "7",
                _ => string.Empty
            },
            RenderPipelineFamily.Lwrp => major switch
            {
                2019 => minor >= 1 ? "6" : "5",
                2018 => "4",
                _ => string.Empty
            },
            _ => string.Empty
        };
    }

    private static string MapUrpAssetVersionToGeneration(int assetVersion, int[]? unityVersion, string fallback) => assetVersion switch
    {
        >= 12 => "17",
        11 => "14",
        9 or 10 => unityVersion is [2022, < 2, ..] ? "13" : "12",
        8 => "10",
        >= 4 and <= 7 => unityVersion is [2020, >= 2, ..] ? "10" : (unityVersion is [2020, ..] ? "8" : "7"),
        _ => fallback
    };
}

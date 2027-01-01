using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

public static class BuildVisualReferenceScene
{
    private const string RootFolder = "Assets/VisualReference";
    private const string SceneName = "VisualReferenceScene";
    private const string SceneAssetPath = RootFolder + "/" + SceneName + ".unity";
    private const string BundleFileName = "visual_reference_scene.bundle";
    private const float AnimationCaptureTime = 0.5f;
    private const float ParticleSimulationTime = 1.25f;
    private const float DefaultShadowDistance = 50f;
    private const int DefaultShadowCascades = 4;
    private const float HdrpFixedExposureForUnitScale = -0.2630344f;

    [Serializable]
    private sealed class ResolutionInfo
    {
        public int width;
        public int height;
    }

    [Serializable]
    private sealed class QualityInfo
    {
        public string shadowResolution;
        public int shadowCascades;
        public float shadowDistance;
        public int antiAliasingSamples;
        public int pixelLightCount;
        public string anisotropicFiltering;
        public int globalTextureMipmapLimit;
        public bool allowHdr;
    }

    [Serializable]
    private sealed class AnimationTimeInfo
    {
        public float animationTimeSeconds;
        public float particleSimulationTimeSeconds;
        public string clipName;
        public float frameRate;
    }

    [Serializable]
    private sealed class AntialiasingInfo
    {
        public string mode;
        public int msaaSampleCount;
        public bool taaJitterEnabled;
    }

    [Serializable]
    private sealed class RenderTargetFormatInfo
    {
        public string colorFormat;
        public string depthFormat;
        public string outputEncoding;
    }

    [Serializable]
    private sealed class CameraInfo
    {
        public string name;
        public float[] position;
        public float[] rotationEuler;
        public float[] forward;
        public float[] up;
        public float fieldOfView;
        public bool orthographic;
        public float orthographicSize;
        public float nearClip;
        public float farClip;
        public string clearFlags;
        public float[] backgroundColor;
        public bool allowHdr;
        public bool allowMsaa;
        public string urpVersion;
        public string urpColorGradingMode;
    }

    [Serializable]
    private sealed class LightEntry
    {
        public string name;
        public string type;
        public float[] position;
        public float[] rotationEuler;
        public float[] direction;
        public float[] color;
        public float colorTemperature;
        public bool useColorTemperature;
        public float intensity;
        public float range;
        public float spotAngle;
        public string shadows;
        public float shadowBias;
        public float shadowNormalBias;
    }

    [Serializable]
    private sealed class LightingInfo
    {
        public string ambientMode;
        public float[] ambientSkyColor;
        public float[] ambientEquatorColor;
        public float[] ambientGroundColor;
        public float ambientIntensity;
        public float reflectionIntensity;
        public string skyboxShaderName;
        public LightEntry[] lights;
    }

    [Serializable]
    private sealed class VolumeInfo
    {
        public bool hasVolume;
        public string tonemappingMode;
        public bool bloomEnabled;
        public float bloomThreshold;
        public float bloomIntensity;
        public float bloomScatter;
        public float postExposure;
        public float contrast;
        public float saturation;
        public float vignetteIntensity;
        public bool fogEnabled;
        public string fogMode;
        public float[] fogColor;
        public float fogDensity;
        public float fogStartDistance;
        public float fogEndDistance;
    }

    [Serializable]
    private sealed class RegionOfInterest
    {
        public string name;
        public string probeKind;
        public int x;
        public int y;
        public int width;
        public int height;
    }

    [Serializable]
    private sealed class VisualReferenceMetadata
    {
        public string referenceId;
        public string sourceKind;
        public string sceneName;
        public string viewName;
        public string unityVersion;
        public string renderPipeline;
        public string renderPipelineVersion;
        public string platform;
        public string graphicsApi;
        public ResolutionInfo resolution;
        public string colorSpace;
        public QualityInfo qualitySettings;
        public CameraInfo cameraSettings;
        public LightingInfo lightingSettings;
        public VolumeInfo volumeSettings;
        public AnimationTimeInfo animationTime;
        public AntialiasingInfo antialiasingSettings;
        public RenderTargetFormatInfo renderTargetFormat;
        public string[] includedProbes;
        public RegionOfInterest[] regionsOfInterest;
        public string referenceImagePath;
        public string referenceImageSha256;
        public string bundlePath;
        public string bundleSha256;
        public string capturedUtc;
    }

    private sealed class ProbeRecord
    {
        public string Name;
        public GameObject Root;
        public Func<Bounds> BoundsAccessor;
    }

    private sealed class ViewSpec
    {
        public string Name;
        public Vector3 Position;
        public Vector3 Target;
        public float FieldOfView;
        public string[] IncludedProbes;
    }

    private sealed class PipelineContext
    {
        public string Pipeline;
        public string PipelineVersion;
        public string ColorSpaceName;
        public int Width;
        public int Height;
        public int MsaaSamples;
        public bool IsUrp => Pipeline == "Urp";
        public bool IsHdrp => Pipeline == "Hdrp";
        public bool IsBuiltIn => Pipeline == "BuiltIn";
        public Shader LitShader;
        public Shader UnlitShader;
        public Shader TerrainShader;
        public Shader ParticleShader;
        public Mesh UnitCubeMesh;
        public Mesh UnitSphereMesh;
        public VolumeInfo Volume = new VolumeInfo();
    }

    private sealed class CharacterRuntimeState
    {
        public GameObject Root;
        public Animator Animator;
        public SkinnedMeshRenderer Renderer;
        public AnimationClip Clip;
        public Transform Spine;
        public Transform Arm;
        public Quaternion ExpectedArmRotation;
        public PlayableGraph Graph;
        public AnimationClipPlayable Playable;
        public Mesh BakedMesh;
        public GameObject ProxyObject;
        public MeshRenderer ProxyRenderer;
    }

    private sealed class CapturedView
    {
        public ViewSpec Spec;
        public CameraInfo CameraSnapshot;
        public string PngFileName;
        public string PngSha256;
        public RegionOfInterest[] Regions;
    }

    public static void Run()
    {
        string outDir = GetArg("-outDir", Path.Combine(Directory.GetParent(Application.dataPath).FullName, "VisualReferenceOut"));
        string pipelineArg = GetArg("-pipeline", "BuiltIn");
        string colorSpaceArg = GetArg("-colorSpace", "Linear");
        int width = ParseIntArg("-width", 640);
        int height = ParseIntArg("-height", 360);
        int msaaArg = ParseIntArg("-msaa", 0);

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException($"Invalid capture resolution: {width}x{height}");
        }

        string pipeline = NormalizePipeline(pipelineArg);
        ColorSpace targetColorSpace = NormalizeColorSpace(colorSpaceArg);
        int msaaSamples = NormalizeMsaa(msaaArg);

        Directory.CreateDirectory(outDir);
        EnsureFolder(RootFolder);

        var ctx = new PipelineContext
        {
            Pipeline = pipeline,
            ColorSpaceName = targetColorSpace == ColorSpace.Linear ? "Linear" : "Gamma",
            Width = width,
            Height = height,
            MsaaSamples = msaaSamples,
            PipelineVersion = ResolvePipelineVersion(pipeline)
        };

        ConfigureProjectSettings(ctx, targetColorSpace);
        ConfigurePipelineAssets(ctx);
        ResolveShaders(ctx);
        EnsureBundledPrimitiveMeshes(ctx);

        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        scene.name = SceneName;
        if (ctx.IsUrp || ctx.IsHdrp)
        {
            ctx.Volume = CreateGlobalVolume(ctx, ctx.IsHdrp);
        }

        var cubemap = CreateStudioReflectionCubemap();
        ConfigureRenderSettingsAndProbe(ctx, cubemap);
        CreateStageFloor(ctx);
        var lights = CreateLighting(ctx);

        var probes = new Dictionary<string, ProbeRecord>(StringComparer.Ordinal);
        probes["ColorChart"] = BuildColorChart(ctx);
        probes["LinearGradients"] = BuildLinearGradients(ctx);
        probes["DielectricMaterials"] = BuildDielectricMaterials(ctx);
        probes["MetallicMaterials"] = BuildMetallicMaterials(ctx);
        probes["MirrorSpheres"] = BuildMirrorSpheres(ctx);
        probes["RoughSurfaces"] = BuildRoughSurfaces(ctx);
        probes["AsymmetricNormalMaps"] = BuildAsymmetricNormalMaps(ctx);
        probes["HdrEmissiveMaterials"] = BuildHdrEmissiveMaterials(ctx);
        probes["Glass"] = BuildGlass(ctx);
        probes["Vegetation"] = BuildVegetation(ctx);
        probes["OverlappingTransparencies"] = BuildOverlappingTransparencies(ctx);
        probes["Terrain"] = BuildTerrain(ctx);
        ParticleSystem particleSystem = BuildParticles(ctx, probes);
        CharacterRuntimeState characterState = BuildAnimatedCharacter(ctx, probes);
        Canvas worldCanvas = BuildWorldSpaceUi(ctx, probes);

        var viewSpecs = BuildViewSpecs();
        var cameras = new List<Camera>();
        foreach (var spec in viewSpecs)
        {
            var cam = CreateCamera(ctx, spec);
            cameras.Add(cam);
        }

        if (worldCanvas != null && cameras.Count > 0)
        {
            worldCanvas.worldCamera = cameras[0];
        }

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        bool savedBeforeCapture = EditorSceneManager.SaveScene(scene, SceneAssetPath);
        if (!savedBeforeCapture)
        {
            throw new InvalidOperationException("Failed to save scene to " + SceneAssetPath);
        }

        ActivateDeterministicAnimationAndParticles(characterState, particleSystem);

        var renderTargetFormat = new RenderTargetFormatInfo
        {
            colorFormat = "ARGB32",
            depthFormat = "Depth24",
            outputEncoding = targetColorSpace == ColorSpace.Linear ? "sRGB" : "Gamma"
        };
        var capturedViews = new List<CapturedView>();
        try
        {
            for (int i = 0; i < viewSpecs.Count; i++)
            {
                var spec = viewSpecs[i];
                var cam = cameras[i];

                if (particleSystem != null)
                {
                    particleSystem.Simulate(ParticleSimulationTime, true, true, true);
                    particleSystem.Pause(true);
                }

                string pngName = spec.Name + ".png";
                string pngPath = Path.Combine(outDir, pngName);
                string pngSha = CaptureCameraToPng(cam, ctx.Width, ctx.Height, targetColorSpace, pngPath);
                var rois = ComputeRegionsOfInterest(cam, ctx.Width, ctx.Height, spec.IncludedProbes, probes);

                capturedViews.Add(new CapturedView
                {
                    Spec = spec,
                    CameraSnapshot = ReadCameraInfo(cam, ctx),
                    PngFileName = pngName,
                    PngSha256 = pngSha,
                    Regions = rois
                });
            }
        }
        finally
        {
            CleanupTemporaryAnimationProxy(characterState);
            ResetParticles(particleSystem);
        }

        AssetDatabase.SaveAssets();
        bool savedFinal = EditorSceneManager.SaveScene(scene, SceneAssetPath);
        if (!savedFinal)
        {
            throw new InvalidOperationException("Failed to re-save scene without pose proxy to " + SceneAssetPath);
        }
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        var qualityInfo = ReadQualityInfo();
        var aaInfo = new AntialiasingInfo
        {
            mode = ctx.MsaaSamples > 1 ? "MSAA" : "None",
            msaaSampleCount = ctx.MsaaSamples,
            taaJitterEnabled = false
        };
        var lightingInfo = ReadLightingInfo(lights);
        var volumeInfo = ReadVolumeInfo(ctx);
        var animationTimeInfo = ReadAnimationTimeInfo(characterState);

        string bundlePath = BuildSceneBundle(outDir);
        string bundleSha = ComputeSha256Hex(bundlePath);
        string capturedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        foreach (var captured in capturedViews)
        {
            string referenceId = string.Format(
                CultureInfo.InvariantCulture,
                "{0}-{1}-{2}-{3}",
                Application.unityVersion,
                ctx.Pipeline,
                ctx.ColorSpaceName,
                captured.Spec.Name);

            var metadata = new VisualReferenceMetadata
            {
                referenceId = referenceId,
                sourceKind = "RealUnityEditor",
                sceneName = SceneName,
                viewName = captured.Spec.Name,
                unityVersion = Application.unityVersion,
                renderPipeline = ctx.Pipeline,
                renderPipelineVersion = ctx.PipelineVersion,
                platform = BuildTarget.StandaloneWindows64.ToString(),
                graphicsApi = SystemInfo.graphicsDeviceType.ToString(),
                resolution = new ResolutionInfo { width = ctx.Width, height = ctx.Height },
                colorSpace = ctx.ColorSpaceName,
                qualitySettings = qualityInfo,
                cameraSettings = captured.CameraSnapshot,
                lightingSettings = lightingInfo,
                volumeSettings = volumeInfo,
                animationTime = animationTimeInfo,
                antialiasingSettings = aaInfo,
                renderTargetFormat = renderTargetFormat,
                includedProbes = captured.Spec.IncludedProbes,
                regionsOfInterest = captured.Regions,
                referenceImagePath = captured.PngFileName,
                referenceImageSha256 = captured.PngSha256,
                bundlePath = BundleFileName,
                bundleSha256 = bundleSha,
                capturedUtc = capturedUtc
            };

            string metaPath = Path.Combine(outDir, captured.Spec.Name + ".metadata.json");
            File.WriteAllText(metaPath, JsonUtility.ToJson(metadata, true));
        }

        Debug.Log(string.Format(
            CultureInfo.InvariantCulture,
            "VISUAL_REFERENCE_DONE unity={0} pipeline={1} pipelineVersion={2} colorSpace={3} graphicsApi={4} views={5} bundle={6} bundleSha256={7}",
            Application.unityVersion,
            ctx.Pipeline,
            ctx.PipelineVersion,
            ctx.ColorSpaceName,
            SystemInfo.graphicsDeviceType,
            capturedViews.Count,
            BundleFileName,
            bundleSha));
    }

    private static string GetArg(string key, string fallback)
    {
        var args = Environment.GetCommandLineArgs();
        int idx = Array.IndexOf(args, key);
        if (idx >= 0 && idx + 1 < args.Length)
        {
            return args[idx + 1];
        }
        return fallback;
    }

    private static int ParseIntArg(string key, int fallback)
    {
        string raw = GetArg(key, string.Empty);
        if (string.IsNullOrEmpty(raw))
        {
            return fallback;
        }
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            throw new ArgumentException($"Invalid integer value for {key}: '{raw}'");
        }
        return value;
    }

    private static string NormalizePipeline(string value)
    {
        if (string.Equals(value, "BuiltIn", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "Built-in", StringComparison.OrdinalIgnoreCase))
        {
            return "BuiltIn";
        }
        if (string.Equals(value, "Urp", StringComparison.OrdinalIgnoreCase))
        {
            return "Urp";
        }
        if (string.Equals(value, "Hdrp", StringComparison.OrdinalIgnoreCase))
        {
            return "Hdrp";
        }
        throw new ArgumentException($"Unsupported -pipeline value '{value}'. Expected BuiltIn, Urp, or Hdrp.");
    }

    private static ColorSpace NormalizeColorSpace(string value)
    {
        if (string.Equals(value, "Linear", StringComparison.OrdinalIgnoreCase))
        {
            return ColorSpace.Linear;
        }
        if (string.Equals(value, "Gamma", StringComparison.OrdinalIgnoreCase))
        {
            return ColorSpace.Gamma;
        }
        throw new ArgumentException($"Unsupported -colorSpace value '{value}'. Expected Linear or Gamma.");
    }

    private static int NormalizeMsaa(int value)
    {
        if (value <= 1) return 1;
        if (value == 2 || value == 4 || value == 8) return value;
        throw new ArgumentException($"Unsupported -msaa value '{value}'. Expected 0, 1, 2, 4, or 8.");
    }

    private static void EnsureFolder(string assetFolder)
    {
        if (!AssetDatabase.IsValidFolder(assetFolder))
        {
            string full = Path.Combine(Directory.GetParent(Application.dataPath).FullName, assetFolder);
            Directory.CreateDirectory(full);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }
    }

    private static string ResolvePipelineVersion(string pipeline)
    {
        if (pipeline == "BuiltIn")
        {
            return Application.unityVersion;
        }

        string targetPackage = pipeline == "Urp"
            ? "com.unity.render-pipelines.universal"
            : "com.unity.render-pipelines.high-definition";

        var packages = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages();
        foreach (var pkg in packages)
        {
            if (string.Equals(pkg.name, targetPackage, StringComparison.Ordinal))
            {
                return pkg.version;
            }
        }

        throw new InvalidOperationException(
            $"VISUAL_REFERENCE_ERROR Requested pipeline '{pipeline}' requires package '{targetPackage}', which is not installed in this project.");
    }

    private static void ConfigureProjectSettings(PipelineContext ctx, ColorSpace colorSpace)
    {
        PlayerSettings.colorSpace = colorSpace;
        QualitySettings.antiAliasing = ctx.MsaaSamples > 1 ? ctx.MsaaSamples : 0;
        QualitySettings.shadows = ShadowQuality.All;
        QualitySettings.shadowResolution = ShadowResolution.High;
        QualitySettings.shadowCascades = DefaultShadowCascades;
        QualitySettings.shadowDistance = DefaultShadowDistance;
        QualitySettings.pixelLightCount = 4;
        QualitySettings.anisotropicFiltering = AnisotropicFiltering.Enable;
    }

    private static void ConfigurePipelineAssets(PipelineContext ctx)
    {
        if (ctx.IsBuiltIn)
        {
            GraphicsSettings.defaultRenderPipeline = null;
            QualitySettings.renderPipeline = null;
            ctx.Volume = new VolumeInfo
            {
                hasVolume = false,
                tonemappingMode = "None",
                bloomEnabled = false,
                bloomThreshold = 0f,
                bloomIntensity = 0f,
                bloomScatter = 0f,
                postExposure = 0f,
                contrast = 0f,
                saturation = 0f,
                vignetteIntensity = 0f
            };
            return;
        }

        if (ctx.IsUrp)
        {
            ConfigureUrpPipeline(ctx);
            return;
        }

        if (ctx.IsHdrp)
        {
            ConfigureHdrpPipeline(ctx);
        }
    }

    private static void ConfigureUrpPipeline(PipelineContext ctx)
    {
        Type urpAssetType = FindType("UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset");
        Type rendererDataType = FindType("UnityEngine.Rendering.Universal.UniversalRendererData");
        if (urpAssetType == null || rendererDataType == null)
        {
            throw new InvalidOperationException(
                "VISUAL_REFERENCE_ERROR URP types (UniversalRenderPipelineAsset / UniversalRendererData) were not found in loaded assemblies.");
        }

        var rendererData = ScriptableObject.CreateInstance(rendererDataType);
        rendererData.name = "VisualReferenceUrpRendererData";
        // Creating renderer data programmatically bypasses the URP editor's resource assignment.
        const string postProcessPath = "Packages/com.unity.render-pipelines.universal/Runtime/Data/PostProcessData.asset";
        var resources = AssetDatabase.LoadAssetAtPath<ScriptableObject>(postProcessPath);
        var postProcessField = rendererDataType.GetField("postProcessData");
        if (resources == null || postProcessField == null || !postProcessField.FieldType.IsInstanceOfType(resources))
            throw new InvalidOperationException("Cannot render the URP reference without the package's post-processing resources.");
        postProcessField.SetValue(rendererData, resources);
        string rendererPath = RootFolder + "/UrpRendererData.asset";
        AssetDatabase.CreateAsset(rendererData, rendererPath);

        RenderPipelineAsset pipelineAsset = CreateUrpAssetInstance(urpAssetType, rendererData);
        pipelineAsset.name = "VisualReferenceUrpPipelineAsset";
        string pipelinePath = RootFolder + "/UrpPipelineAsset.asset";
        AssetDatabase.CreateAsset(pipelineAsset, pipelinePath);

        SetMemberOrSerializedProperty(pipelineAsset, new[] { "supportsHDR", "m_SupportsHDR" }, true);
        SetMemberOrSerializedProperty(pipelineAsset, new[] { "msaaSampleCount", "m_MSAA" }, ctx.MsaaSamples);
        SetMemberOrSerializedProperty(pipelineAsset, new[] { "shadowDistance", "m_ShadowDistance" }, DefaultShadowDistance);
        SetMemberOrSerializedProperty(pipelineAsset, new[] { "shadowCascadeCount", "m_ShadowCascadeCount" }, DefaultShadowCascades);
        SetMemberOrSerializedProperty(pipelineAsset, new[] { "mainLightShadowmapResolution", "m_MainLightShadowmapResolution" }, 2048);
        SetMemberOrSerializedProperty(pipelineAsset, new[] { "additionalLightsShadowmapResolution", "m_AdditionalLightsShadowmapResolution" }, 1024);
        SetMemberOrSerializedProperty(pipelineAsset, new[] { "additionalLightsRenderingMode", "m_AdditionalLightsRenderingMode" }, 1);
        SetMemberOrSerializedProperty(pipelineAsset, new[] { "supportsCameraDepthTexture", "m_RequireDepthTexture" }, true);
        SetMemberOrSerializedProperty(pipelineAsset, new[] { "supportsCameraOpaqueTexture", "m_RequireOpaqueTexture" }, true);

        EditorUtility.SetDirty(rendererData);
        EditorUtility.SetDirty(pipelineAsset);

        GraphicsSettings.defaultRenderPipeline = pipelineAsset;
        QualitySettings.renderPipeline = pipelineAsset;

    }

    private static RenderPipelineAsset CreateUrpAssetInstance(Type urpAssetType, ScriptableObject rendererData)
    {
        var createMethods = urpAssetType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == "Create")
            .OrderByDescending(m => m.GetParameters().Length);

        foreach (var method in createMethods)
        {
            var parameters = method.GetParameters();
            if (parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(rendererData))
            {
                var created = method.Invoke(null, new object[] { rendererData }) as RenderPipelineAsset;
                if (created != null)
                {
                    return created;
                }
            }
        }

        var fallback = ScriptableObject.CreateInstance(urpAssetType) as RenderPipelineAsset;
        if (fallback == null)
        {
            throw new InvalidOperationException("VISUAL_REFERENCE_ERROR Failed to instantiate UniversalRenderPipelineAsset.");
        }
        return fallback;
    }

    private static void ConfigureHdrpPipeline(PipelineContext ctx)
    {
        Type hdrpAssetType = FindType("UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset");
        if (hdrpAssetType == null)
        {
            throw new InvalidOperationException(
                "VISUAL_REFERENCE_ERROR HDRP type (HDRenderPipelineAsset) was not found in loaded assemblies.");
        }

        var pipelineAsset = ScriptableObject.CreateInstance(hdrpAssetType) as RenderPipelineAsset;
        if (pipelineAsset == null)
        {
            throw new InvalidOperationException("VISUAL_REFERENCE_ERROR Failed to instantiate HDRenderPipelineAsset.");
        }

        pipelineAsset.name = "VisualReferenceHdrpPipelineAsset";
        string pipelinePath = RootFolder + "/HdrpPipelineAsset.asset";
        AssetDatabase.CreateAsset(pipelineAsset, pipelinePath);
        EditorUtility.SetDirty(pipelineAsset);

        GraphicsSettings.defaultRenderPipeline = pipelineAsset;
        QualitySettings.renderPipeline = pipelineAsset;
        EnsureHdrpGlobalSettingsResources();
    }

    private static void EnsureHdrpGlobalSettingsResources()
    {
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        ForceImportPackageShaderGraphs("com.unity.render-pipelines.high-definition");
        ForceImportPackageShaderGraphs("com.unity.render-pipelines.core");

        Type globalSettingsType = FindType("UnityEngine.Rendering.HighDefinition.HDRenderPipelineGlobalSettings");
        Type hdrpPipelineType = FindType("UnityEngine.Rendering.HighDefinition.HDRenderPipeline");
        if (globalSettingsType == null)
        {
            return;
        }

        UnityEngine.Object globalSettings = null;
        var ensureMethod = globalSettingsType.GetMethod(
            "Ensure",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null,
            new[] { typeof(bool) },
            null);
        if (ensureMethod != null)
        {
            globalSettings = ensureMethod.Invoke(null, new object[] { true }) as UnityEngine.Object;
        }

        if (globalSettings == null)
        {
            var instanceProp = globalSettingsType.GetProperty("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            globalSettings = instanceProp?.GetValue(null, null) as UnityEngine.Object;
        }

        if (globalSettings == null)
        {
            return;
        }

        Type editorGraphicsSettingsType = FindType("UnityEditor.Rendering.EditorGraphicsSettings");
        if (editorGraphicsSettingsType != null)
        {
            var populateMethod = editorGraphicsSettingsType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "PopulateRenderPipelineGraphicsSettings"
                    && m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType.IsInstanceOfType(globalSettings));
            if (populateMethod != null)
            {
                populateMethod.Invoke(null, new object[] { globalSettings });
            }

            if (hdrpPipelineType != null)
            {
                var setAssetMethod = editorGraphicsSettingsType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "SetRenderPipelineGlobalSettingsAsset"
                        && !m.IsGenericMethodDefinition
                        && m.GetParameters().Length == 2
                        && m.GetParameters()[0].ParameterType == typeof(Type)
                        && m.GetParameters()[1].ParameterType.IsInstanceOfType(globalSettings));
                if (setAssetMethod != null)
                {
                    setAssetMethod.Invoke(null, new object[] { hdrpPipelineType, globalSettings });
                }
            }
        }

        int populatedCount = PopulateMissingResourcePathFields(globalSettings);
        Debug.Log($"[VisualReference] HDRP global settings resource recovery populated {populatedCount} missing field(s).");

        EditorUtility.SetDirty(globalSettings);
        AssetDatabase.SaveAssets();
    }

    private static void ForceImportPackageShaderGraphs(string packageName)
    {
        var pkg = UnityEditor.PackageManager.PackageInfo.FindForPackageName(packageName);
        if (pkg == null || string.IsNullOrEmpty(pkg.resolvedPath) || !Directory.Exists(pkg.resolvedPath))
        {
            return;
        }

        string rootResolved = pkg.resolvedPath.Replace('\\', '/').TrimEnd('/');
        foreach (string diskFile in Directory.GetFiles(pkg.resolvedPath, "*", SearchOption.AllDirectories))
        {
            if (!diskFile.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalized = diskFile.Replace('\\', '/');
            if (!normalized.StartsWith(rootResolved + "/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string relative = normalized.Substring(rootResolved.Length + 1);
            string assetPath = "Packages/" + packageName + "/" + relative;
            if (AssetDatabase.LoadAssetAtPath<Shader>(assetPath) == null)
            {
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            }
        }
    }

    private static int PopulateMissingResourcePathFields(UnityEngine.Object globalSettings)
    {
        Type resourceAttrBaseType = FindType("UnityEngine.Rendering.ResourcePathsBaseAttribute");
        Type resourcesInterfaceType = FindType("UnityEngine.Rendering.IRenderPipelineResources");
        if (resourceAttrBaseType == null || resourcesInterfaceType == null)
        {
            return 0;
        }

        var settingsListProp = globalSettings.GetType().GetProperty(
            "settingsList",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var settingsEnumerable = settingsListProp?.GetValue(globalSettings, null) as System.Collections.IEnumerable;
        if (settingsEnumerable == null)
        {
            return 0;
        }

        var pathsProp = resourceAttrBaseType.GetProperty("paths", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var locationProp = resourceAttrBaseType.GetProperty("location", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var isFieldProp = resourceAttrBaseType.GetProperty("isField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (pathsProp == null || locationProp == null)
        {
            return 0;
        }

        int populated = 0;
        foreach (object entry in settingsEnumerable)
        {
            if (entry == null || !resourcesInterfaceType.IsInstanceOfType(entry))
            {
                continue;
            }

            Type entryType = entry.GetType();
            var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(entryType.Assembly);
            string rootPrefix = pkg != null ? "Packages/" + pkg.name + "/" : "Assets/";

            foreach (FieldInfo field in entryType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                object attr = field.GetCustomAttributes(resourceAttrBaseType, true).FirstOrDefault();
                if (attr == null)
                {
                    continue;
                }

                string[] paths = pathsProp.GetValue(attr, null) as string[];
                if (paths == null || paths.Length == 0)
                {
                    continue;
                }

                int searchType = Convert.ToInt32(locationProp.GetValue(attr, null), CultureInfo.InvariantCulture);
                bool isField = isFieldProp != null && Convert.ToBoolean(isFieldProp.GetValue(attr, null), CultureInfo.InvariantCulture);

                if (isField || (!field.FieldType.IsArray && paths.Length == 1))
                {
                    object current = field.GetValue(entry);
                    if (IsUnityNull(current))
                    {
                        UnityEngine.Object loaded = LoadResourcePathAsset(rootPrefix, paths[0], field.FieldType, searchType);
                        if (loaded != null)
                        {
                            field.SetValue(entry, loaded);
                            populated++;
                        }
                        else
                        {
                            Debug.LogWarning($"[VisualReference] Could not load HDRP resource field {entryType.Name}.{field.Name} from '{paths[0]}'.");
                        }
                    }
                }
                else if (field.FieldType.IsArray)
                {
                    Type elemType = field.FieldType.GetElementType();
                    var arr = field.GetValue(entry) as Array;
                    if (arr == null || arr.Length < paths.Length)
                    {
                        var resized = Array.CreateInstance(elemType, paths.Length);
                        if (arr != null)
                        {
                            Array.Copy(arr, resized, arr.Length);
                        }
                        arr = resized;
                        field.SetValue(entry, arr);
                    }

                    for (int i = 0; i < paths.Length; i++)
                    {
                        if (IsUnityNull(arr.GetValue(i)))
                        {
                            UnityEngine.Object loaded = LoadResourcePathAsset(rootPrefix, paths[i], elemType, searchType);
                            if (loaded != null)
                            {
                                arr.SetValue(loaded, i);
                                populated++;
                            }
                            else
                            {
                                Debug.LogWarning($"[VisualReference] Could not load HDRP resource array element {entryType.Name}.{field.Name}[{i}] from '{paths[i]}'.");
                            }
                        }
                    }
                }
            }
        }

        return populated;
    }

    private static bool IsUnityNull(object value)
    {
        if (value == null)
        {
            return true;
        }

        if (value is UnityEngine.Object unityObj)
        {
            return unityObj == null;
        }

        return false;
    }

    private static UnityEngine.Object LoadResourcePathAsset(string rootPrefix, string relativePath, Type assetType, int searchType)
    {
        if (string.IsNullOrEmpty(relativePath) || assetType == null)
        {
            return null;
        }

        switch (searchType)
        {
            case 1:
                return assetType == typeof(Shader)
                    ? Shader.Find(relativePath)
                    : Resources.GetBuiltinResource(assetType, relativePath);
            case 2:
                return assetType == typeof(Shader)
                    ? Shader.Find(relativePath)
                    : AssetDatabase.GetBuiltinExtraResource(assetType, relativePath);
            case 3:
                return Shader.Find(relativePath);
            default:
            {
                string fullPath = relativePath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                    ? relativePath
                    : rootPrefix + relativePath;

                UnityEngine.Object loaded = TryLoadAssetOrSubAsset(fullPath, assetType);
                if (loaded == null)
                {
                    AssetDatabase.ImportAsset(fullPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                    loaded = TryLoadAssetOrSubAsset(fullPath, assetType);
                }

                return loaded;
            }
        }
    }

    private static UnityEngine.Object TryLoadAssetOrSubAsset(string assetPath, Type assetType)
    {
        UnityEngine.Object loaded = AssetDatabase.LoadAssetAtPath(assetPath, assetType);
        if (loaded != null)
        {
            return loaded;
        }

        UnityEngine.Object[] all = AssetDatabase.LoadAllAssetsAtPath(assetPath);
        if (all != null)
        {
            foreach (UnityEngine.Object candidate in all)
            {
                if (candidate != null && assetType.IsInstanceOfType(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static VolumeInfo CreateGlobalVolume(PipelineContext ctx, bool includeHdrpOverrides)
    {
        Type volumeType = FindType("UnityEngine.Rendering.Volume");
        Type profileType = FindType("UnityEngine.Rendering.VolumeProfile");
        if (volumeType == null || profileType == null)
        {
            throw new InvalidOperationException(
                "VISUAL_REFERENCE_ERROR Core SRP Volume types were not found in loaded assemblies.");
        }

        var profile = ScriptableObject.CreateInstance(profileType);
        profile.name = "VisualReferenceVolumeProfile";
        string profilePath = RootFolder + "/VisualReferenceVolumeProfile.asset";
        AssetDatabase.CreateAsset(profile, profilePath);

        string nsPrefix = includeHdrpOverrides
            ? "UnityEngine.Rendering.HighDefinition."
            : "UnityEngine.Rendering.Universal.";

        Type tonemappingType = FindType(nsPrefix + "Tonemapping");
        Type bloomType = FindType(nsPrefix + "Bloom");
        if (tonemappingType == null || bloomType == null)
        {
            throw new InvalidOperationException("The pipeline must provide Tonemapping and Bloom to capture the reference.");
        }
        var tonemapping = AddVolumeComponent(profile, tonemappingType);
        SetVolumeEnumParameter(tonemapping, "mode", "ACES");
        var bloom = AddVolumeComponent(profile, bloomType);
        SetVolumeParameter(bloom, "threshold", 1.0f);
        SetVolumeParameter(bloom, "intensity", 0.35f);
        SetVolumeParameter(bloom, "scatter", 0.65f);

        float postExposure = 0f;

        if (includeHdrpOverrides)
        {
            Type exposureType = FindType(nsPrefix + "Exposure");
            if (exposureType != null)
            {
                var exposure = AddVolumeComponent(profile, exposureType);
                SetVolumeEnumParameter(exposure, "mode", "Fixed");
                SetVolumeParameter(exposure, "fixedExposure", HdrpFixedExposureForUnitScale);
                postExposure = HdrpFixedExposureForUnitScale;
            }

            Type visualEnvType = FindType(nsPrefix + "VisualEnvironment");
            if (visualEnvType != null)
            {
                var visualEnv = AddVolumeComponent(profile, visualEnvType);
                SetVolumeEnumParameter(visualEnv, "skyType", "Gradient");
                SetVolumeEnumParameter(visualEnv, "skyAmbientMode", "Dynamic");
            }

            Type gradientSkyType = FindType(nsPrefix + "GradientSky");
            if (gradientSkyType != null)
            {
                var sky = AddVolumeComponent(profile, gradientSkyType);
                SetVolumeParameter(sky, "top", new Color(0.24f, 0.42f, 0.72f, 1f));
                SetVolumeParameter(sky, "middle", new Color(0.55f, 0.62f, 0.70f, 1f));
                SetVolumeParameter(sky, "bottom", new Color(0.22f, 0.21f, 0.20f, 1f));
                SetVolumeParameter(sky, "exposure", 0f);
            }
        }

        EditorUtility.SetDirty(profile);

        var volumeGo = new GameObject("GlobalVolume");
        var volume = volumeGo.AddComponent(volumeType);
        SetMemberOrSerializedProperty(volume, new[] { "isGlobal" }, true);
        SetMemberOrSerializedProperty(volume, new[] { "priority" }, 1f);
        SetMemberOrSerializedProperty(volume, new[] { "weight" }, 1f);
        SetMemberOrSerializedProperty(volume, new[] { "sharedProfile", "m_Profile" }, profile);

        if (volumeGo.scene != SceneManager.GetActiveScene() ||
            new SerializedObject(volume).FindProperty("sharedProfile")?.objectReferenceValue != profile)
        {
            throw new InvalidOperationException("Global volume or its profile is missing from the captured scene.");
        }
        var toneMode = ReadVolumeParameter(tonemapping, "mode");
        if (!string.Equals(toneMode.ToString(), "ACES", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The captured profile must have ACES enabled.");
        return new VolumeInfo
        {
            hasVolume = true,
            tonemappingMode = toneMode.ToString(),
            bloomEnabled = true,
            bloomThreshold = (float)ReadVolumeParameter(bloom, "threshold"),
            bloomIntensity = (float)ReadVolumeParameter(bloom, "intensity"),
            bloomScatter = (float)ReadVolumeParameter(bloom, "scatter"),
            postExposure = postExposure,
            contrast = 0f,
            saturation = 0f,
            vignetteIntensity = 0f
        };
    }

    private static object ReadVolumeParameter(UnityEngine.Object component, string fieldName)
    {
        var parameter = component.GetType().GetField(fieldName)?.GetValue(component);
        if (parameter == null || !(parameter.GetType().GetProperty("overrideState")?.GetValue(parameter) is true))
            throw new InvalidOperationException($"Missing active override for {component.name}.{fieldName}.");
        return parameter.GetType().GetProperty("value")?.GetValue(parameter)
            ?? throw new InvalidOperationException($"Missing value for {component.name}.{fieldName}.");
    }

    private static UnityEngine.Object AddVolumeComponent(ScriptableObject profile, Type componentType)
    {
        var addMethod = profile.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "Add" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(bool));

        if (addMethod == null)
        {
            throw new InvalidOperationException("VolumeProfile.Add<T>(bool) method was not found.");
        }

        var component = addMethod.MakeGenericMethod(componentType).Invoke(profile, new object[] { true }) as UnityEngine.Object;
        if (component == null)
        {
            throw new InvalidOperationException("Failed to add volume component: " + componentType.FullName);
        }

        SetMemberOrSerializedProperty(component, new[] { "active" }, true);
        AssetDatabase.AddObjectToAsset(component, profile);
        EditorUtility.SetDirty(component);
        return component;
    }

    private static void SetVolumeParameter(UnityEngine.Object component, string fieldName, object value)
    {
        var field = component.GetType().GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (field == null) return;
        object param = field.GetValue(component);
        if (param == null) return;

        var overrideField = param.GetType().GetField("overrideState", BindingFlags.Public | BindingFlags.Instance);
        if (overrideField != null)
        {
            overrideField.SetValue(param, true);
        }
        else
        {
            var overrideProp = param.GetType().GetProperty("overrideState", BindingFlags.Public | BindingFlags.Instance);
            if (overrideProp != null && overrideProp.CanWrite)
            {
                overrideProp.SetValue(param, true, null);
            }
        }

        var valueProp = param.GetType().GetProperty("value", BindingFlags.Public | BindingFlags.Instance);
        if (valueProp != null && valueProp.CanWrite && valueProp.PropertyType.IsInstanceOfType(value))
        {
            valueProp.SetValue(param, value, null);
            return;
        }

        var valueField = param.GetType().GetField("m_Value", BindingFlags.NonPublic | BindingFlags.Instance);
        if (valueField != null && valueField.FieldType.IsInstanceOfType(value))
        {
            valueField.SetValue(param, value);
        }
    }

    private static void SetVolumeEnumParameter(UnityEngine.Object component, string fieldName, string enumName)
    {
        var field = component.GetType().GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (field == null) return;
        object param = field.GetValue(component);
        if (param == null) return;

        var valueProp = param.GetType().GetProperty("value", BindingFlags.Public | BindingFlags.Instance);
        if (valueProp == null) return;

        object enumValue = null;
        if (valueProp.PropertyType.IsEnum)
        {
            try
            {
                enumValue = Enum.Parse(valueProp.PropertyType, enumName, true);
            }
            catch
            {
                return;
            }
        }
        else if (valueProp.PropertyType == typeof(int))
        {
            Type skyEnum = FindType("UnityEngine.Rendering.HighDefinition.SkyType");
            if (skyEnum != null && Enum.IsDefined(skyEnum, enumName))
            {
                enumValue = Convert.ToInt32(Enum.Parse(skyEnum, enumName, true), CultureInfo.InvariantCulture);
            }
        }

        if (enumValue == null) return;
        SetVolumeParameter(component, fieldName, enumValue);
    }

    private static void ResolveShaders(PipelineContext ctx)
    {
        if (ctx.IsBuiltIn)
        {
            ctx.LitShader = RequireShader("Standard");
            ctx.UnlitShader = RequireShader("Unlit/Texture");
            ctx.TerrainShader = FindFirstShader("Nature/Terrain/Standard", "Standard");
            ctx.ParticleShader = FindFirstShader("Particles/Standard Unlit", "Legacy Shaders/Particles/Alpha Blended", "Sprites/Default");
        }
        else if (ctx.IsUrp)
        {
            ctx.LitShader = RequireShader("Universal Render Pipeline/Lit");
            ctx.UnlitShader = RequireShader("Universal Render Pipeline/Unlit");
            ctx.TerrainShader = FindFirstShader("Universal Render Pipeline/Terrain/Lit", "Universal Render Pipeline/Lit");
            ctx.ParticleShader = FindFirstShader("Universal Render Pipeline/Particles/Unlit", "Universal Render Pipeline/Unlit");
        }
        else
        {
            ctx.LitShader = RequireShader("HDRP/Lit");
            ctx.UnlitShader = RequireShader("HDRP/Unlit");
            ctx.TerrainShader = FindFirstShader("HDRP/TerrainLit", "HDRP/Lit");
            ctx.ParticleShader = FindFirstShader("HDRP/Unlit");
        }
    }

    private static Shader RequireShader(string name)
    {
        var shader = Shader.Find(name);
        if (shader == null)
        {
            throw new InvalidOperationException("VISUAL_REFERENCE_ERROR Required shader not found: " + name);
        }
        return shader;
    }

    private static Shader FindFirstShader(params string[] candidates)
    {
        foreach (var name in candidates)
        {
            var shader = Shader.Find(name);
            if (shader != null)
            {
                return shader;
            }
        }
        throw new InvalidOperationException("VISUAL_REFERENCE_ERROR None of the required shaders were found: " + string.Join(", ", candidates));
    }

    private static Cubemap CreateStudioReflectionCubemap()
    {
        const int w = 512;
        const int h = 256;
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
        var pixels = new Color32[w * h];

        Quaternion keyRot = Quaternion.Euler(42f, -32f, 0f);
        Vector3 sunDir = -(keyRot * Vector3.forward).normalized;

        for (int y = 0; y < h; y++)
        {
            float v = (y + 0.5f) / h;
            float phi = (v - 0.5f) * Mathf.PI;
            float cosPhi = Mathf.Cos(phi);
            float sinPhi = Mathf.Sin(phi);

            for (int x = 0; x < w; x++)
            {
                float u = (x + 0.5f) / w;
                float theta = (u - 0.5f) * 2f * Mathf.PI;
                Vector3 dir = new Vector3(Mathf.Sin(theta) * cosPhi, sinPhi, Mathf.Cos(theta) * cosPhi).normalized;

                Color c;
                if (dir.y >= 0f)
                {
                    float t = Mathf.Pow(Mathf.Clamp01(dir.y), 0.55f);
                    c = Color.Lerp(new Color(0.76f, 0.80f, 0.86f), new Color(0.16f, 0.36f, 0.72f), t);
                }
                else
                {
                    float checker = ((Mathf.FloorToInt(u * 16f) + Mathf.FloorToInt(v * 8f)) & 1) == 0 ? 1f : 0.65f;
                    c = Color.Lerp(new Color(0.32f, 0.30f, 0.28f), new Color(0.16f, 0.16f, 0.18f), Mathf.Clamp01(-dir.y)) * checker;
                }

                float horizonBand = Mathf.Exp(-Mathf.Abs(dir.y) * 26f);
                c = Color.Lerp(c, new Color(0.95f, 0.95f, 0.98f), horizonBand * 0.45f);

                if (Mathf.Abs(dir.y - 0.18f) < 0.08f)
                {
                    if (dir.x > 0.92f) c = new Color(0.95f, 0.18f, 0.18f);
                    else if (dir.x < -0.92f) c = new Color(0.12f, 0.85f, 0.95f);
                    else if (dir.z > 0.92f) c = new Color(0.98f, 0.85f, 0.15f);
                    else if (dir.z < -0.92f) c = new Color(0.92f, 0.20f, 0.88f);
                }

                float sunDot = Vector3.Dot(dir, sunDir);
                if (sunDot > 0.985f)
                {
                    float s = Mathf.InverseLerp(0.985f, 0.998f, sunDot);
                    c = Color.Lerp(c, new Color(1f, 0.96f, 0.88f), s);
                }

                pixels[y * w + x] = c;
            }
        }

        tex.SetPixels32(pixels);
        tex.Apply();

        string path = RootFolder + "/StudioReflectionCubemap.png";
        File.WriteAllBytes(path, tex.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(tex);
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        var imp = (TextureImporter)AssetImporter.GetAtPath(path);
        var settings = new TextureImporterSettings();
        imp.ReadTextureSettings(settings);
        settings.textureShape = TextureImporterShape.TextureCube;
        settings.cubemapConvolution = TextureImporterCubemapConvolution.Specular;
        imp.SetTextureSettings(settings);
        imp.generateCubemap = TextureImporterGenerateCubemap.AutoCubemap;
        imp.sRGBTexture = true;
        imp.mipmapEnabled = true;
        imp.isReadable = true;
        imp.wrapMode = TextureWrapMode.Clamp;
        imp.filterMode = FilterMode.Trilinear;
        imp.textureCompression = TextureImporterCompression.Uncompressed;
        imp.maxTextureSize = 512;
        imp.SaveAndReimport();

        var cubemap = AssetDatabase.LoadAssetAtPath<Cubemap>(path);
        if (cubemap == null)
        {
            throw new InvalidOperationException("Failed to import StudioReflectionCubemap as Cubemap.");
        }
        return cubemap;
    }

    private static void ConfigureRenderSettingsAndProbe(PipelineContext ctx, Cubemap cubemap)
    {
        RenderSettings.ambientMode = AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.28f, 0.36f, 0.50f, 1f);
        RenderSettings.ambientEquatorColor = new Color(0.26f, 0.26f, 0.28f, 1f);
        RenderSettings.ambientGroundColor = new Color(0.14f, 0.13f, 0.12f, 1f);
        RenderSettings.ambientIntensity = 1.0f;
        RenderSettings.fog = false;
        RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
        RenderSettings.customReflectionTexture = cubemap;
        RenderSettings.reflectionIntensity = 1.0f;
        RenderSettings.defaultReflectionResolution = 128;

        Shader skyboxShader = Shader.Find("Skybox/Cubemap");
        if (skyboxShader != null)
        {
            var skyMat = new Material(skyboxShader) { name = "StudioSkybox" };
            skyMat.SetTexture("_Tex", cubemap);
            if (skyMat.HasProperty("_Tint")) skyMat.SetColor("_Tint", new Color(0.5f, 0.5f, 0.5f, 1f));
            if (skyMat.HasProperty("_Exposure")) skyMat.SetFloat("_Exposure", 1.0f);
            AssetDatabase.CreateAsset(skyMat, RootFolder + "/StudioSkybox.mat");
            RenderSettings.skybox = skyMat;
        }

        var probeGo = new GameObject("StudioReflectionProbe");
        probeGo.transform.position = new Vector3(0f, 2.2f, 2.0f);
        var probe = probeGo.AddComponent<ReflectionProbe>();
        probe.mode = ReflectionProbeMode.Custom;
        probe.customBakedTexture = cubemap;
        probe.resolution = 128;
        probe.hdr = true;
        probe.size = new Vector3(24f, 12f, 20f);
        probe.center = Vector3.zero;
        probe.intensity = 1.0f;
        probe.boxProjection = false;
    }

    private static void EnsureBundledPrimitiveMeshes(PipelineContext ctx)
    {
        ctx.UnitCubeMesh = CloneAndSavePrimitiveMesh(PrimitiveType.Cube, "Mesh_UnitCube");
        ctx.UnitSphereMesh = CloneAndSavePrimitiveMesh(PrimitiveType.Sphere, "Mesh_UnitSphere");
    }

    private static Mesh CloneAndSavePrimitiveMesh(PrimitiveType primitiveType, string meshName)
    {
        var temp = GameObject.CreatePrimitive(primitiveType);
        try
        {
            var src = temp.GetComponent<MeshFilter>().sharedMesh;
            var clone = UnityEngine.Object.Instantiate(src);
            clone.name = meshName;
            if (clone.tangents == null || clone.tangents.Length != clone.vertexCount)
            {
                clone.RecalculateTangents();
            }
            clone.RecalculateBounds();
            AssetDatabase.CreateAsset(clone, RootFolder + "/" + meshName + ".asset");
            return clone;
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(temp);
        }
    }

    private static GameObject CreateBundledPrimitive(PipelineContext ctx, PrimitiveType primitiveType)
    {
        var go = new GameObject(primitiveType.ToString());
        var mf = go.AddComponent<MeshFilter>();
        mf.sharedMesh = primitiveType == PrimitiveType.Sphere ? ctx.UnitSphereMesh : ctx.UnitCubeMesh;
        go.AddComponent<MeshRenderer>();
        return go;
    }

    private static void CreateStageFloor(PipelineContext ctx)
    {
        var floor = CreateBundledPrimitive(ctx, PrimitiveType.Cube);
        floor.name = "StageFloor";
        floor.transform.position = new Vector3(0f, -0.1f, 3.0f);
        floor.transform.localScale = new Vector3(22f, 0.2f, 18f);
        var mat = CreateLitMaterial(ctx, "Mat_StageFloor", new Color(0.46f, 0.46f, 0.48f, 1f), 0f, 0.12f);
        floor.GetComponent<Renderer>().sharedMaterial = mat;
    }

    private static List<LightEntry> CreateLighting(PipelineContext ctx)
    {
        var entries = new List<LightEntry>();

        var keyGo = new GameObject("KeyDirectionalLight");
        keyGo.transform.rotation = Quaternion.Euler(42f, -32f, 0f);
        var key = keyGo.AddComponent<Light>();
        key.type = LightType.Directional;
        key.color = new Color(1.0f, 0.96f, 0.90f, 1f);
        key.intensity = ctx.IsHdrp ? 1.6f * Mathf.PI : 1.6f;
        key.shadows = LightShadows.Soft;
        key.shadowBias = 0.03f;
        key.shadowNormalBias = 0.35f;
        key.shadowStrength = 1.0f;
        ConfigureHdrpLightIfNeeded(ctx, key, key.intensity, "Lux");
        entries.Add(CaptureLightEntry(key));

        var pointGo = new GameObject("WarmAccentPointLight");
        pointGo.transform.position = new Vector3(-3.2f, 2.35f, 0.85f);
        var point = pointGo.AddComponent<Light>();
        point.type = LightType.Point;
        point.color = new Color(1.0f, 0.72f, 0.45f, 1f);
        point.range = 7.0f;
        point.intensity = ctx.IsHdrp ? 8.0f : 2.0f;
        point.shadows = LightShadows.None;
        ConfigureHdrpLightIfNeeded(ctx, point, point.intensity, "Candela");
        entries.Add(CaptureLightEntry(point));

        var spotGo = new GameObject("CoolRimSpotLight");
        spotGo.transform.position = new Vector3(4.2f, 3.8f, -1.6f);
        spotGo.transform.LookAt(new Vector3(4.1f, 0.9f, 2.0f));
        var spot = spotGo.AddComponent<Light>();
        spot.type = LightType.Spot;
        spot.color = new Color(0.45f, 0.75f, 1.0f, 1f);
        spot.range = 9.0f;
        spot.spotAngle = 48.0f;
        spot.intensity = ctx.IsHdrp ? 14.0f : 2.5f;
        spot.shadows = LightShadows.None;
        ConfigureHdrpLightIfNeeded(ctx, spot, spot.intensity, "Candela");
        entries.Add(CaptureLightEntry(spot));

        return entries;
    }

    private static string ConfigureHdrpLightIfNeeded(PipelineContext ctx, Light light, float intensity, string preferredUnit)
    {
        if (!ctx.IsHdrp)
        {
            return "UnityLegacy";
        }

        Type hdLightType = FindType("UnityEngine.Rendering.HighDefinition.HDAdditionalLightData");
        if (hdLightType != null)
        {
            var data = light.gameObject.AddComponent(hdLightType);
            var setIntensity = hdLightType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "SetIntensity" && m.GetParameters().Length == 2);
            if (setIntensity != null)
            {
                Type unitEnum = setIntensity.GetParameters()[1].ParameterType;
                if (unitEnum.IsEnum && Enum.IsDefined(unitEnum, preferredUnit))
                {
                    object unitValue = Enum.Parse(unitEnum, preferredUnit, true);
                    setIntensity.Invoke(data, new object[] { intensity, unitValue });
                    return preferredUnit;
                }
            }
            SetMemberOrSerializedProperty(data, new[] { "m_Intensity", "intensity" }, intensity);
        }
        return preferredUnit;
    }

    private static LightEntry CaptureLightEntry(Light light)
    {
        return new LightEntry
        {
            name = light.gameObject.name,
            type = light.type.ToString(),
            position = ToFloat3(light.transform.position),
            rotationEuler = ToFloat3(light.transform.eulerAngles),
            direction = ToFloat3(light.transform.forward),
            color = ToFloat4(light.color),
            colorTemperature = light.colorTemperature,
            useColorTemperature = light.useColorTemperature,
            intensity = light.intensity,
            range = light.range,
            spotAngle = light.spotAngle,
            shadows = light.shadows.ToString(),
            shadowBias = light.shadowBias,
            shadowNormalBias = light.shadowNormalBias
        };
    }

    private static ProbeRecord BuildColorChart(PipelineContext ctx)
    {
        var root = new GameObject("ColorChart");
        root.transform.position = new Vector3(-5.20f, 1.45f, 5.10f);

        var frame = CreateBundledPrimitive(ctx, PrimitiveType.Cube);
        frame.name = "BoardFrame";
        frame.transform.SetParent(root.transform, false);
        frame.transform.localPosition = new Vector3(0f, 0f, 0.04f);
        frame.transform.localScale = new Vector3(2.44f, 1.67f, 0.06f);
        frame.GetComponent<Renderer>().sharedMaterial = CreateLitMaterial(ctx, "Mat_ChartBorder", new Color(0.05f, 0.05f, 0.055f, 1f), 0f, 0.1f);

        Color32[] patchesTopToBottom =
        {
            new Color32(115, 82, 68, 255), new Color32(194, 150, 130, 255), new Color32(98, 122, 157, 255),
            new Color32(87, 108, 67, 255), new Color32(133, 128, 177, 255), new Color32(103, 189, 170, 255),
            new Color32(214, 126, 44, 255), new Color32(80, 91, 166, 255), new Color32(193, 90, 99, 255),
            new Color32(94, 60, 108, 255), new Color32(157, 188, 64, 255), new Color32(224, 163, 46, 255),
            new Color32(56, 61, 150, 255), new Color32(70, 148, 73, 255), new Color32(175, 54, 60, 255),
            new Color32(231, 199, 31, 255), new Color32(187, 86, 149, 255), new Color32(8, 133, 161, 255),
            new Color32(243, 243, 242, 255), new Color32(200, 200, 200, 255), new Color32(160, 160, 160, 255),
            new Color32(122, 122, 121, 255), new Color32(85, 85, 85, 255), new Color32(52, 52, 52, 255)
        };

        const int w = 192;
        const int h = 128;
        const int cell = 32;
        const int border = 2;
        var pixels = new Color32[w * h];
        var dark = new Color32(18, 18, 20, 255);

        for (int y = 0; y < h; y++)
        {
            int rowFromBottom = y / cell;
            int rowFromTop = 3 - rowFromBottom;
            int ly = y % cell;
            for (int x = 0; x < w; x++)
            {
                int col = x / cell;
                int lx = x % cell;
                bool isBorder = lx < border || lx >= cell - border || ly < border || ly >= cell - border;
                pixels[y * w + x] = isBorder ? dark : patchesTopToBottom[rowFromTop * 6 + col];
            }
        }

        var tex = SavePngTexture("tex_color_chart.png", w, h, pixels, true, FilterMode.Point, TextureWrapMode.Clamp, false, false);
        var panel = CreateFacingQuad("ColorChartPanel", root.transform, 2.30f, 1.53f, "Mesh_ColorChartQuad");
        panel.GetComponent<Renderer>().sharedMaterial = CreateUnlitMaterial(ctx, "Mat_ColorChart", Color.white, tex);

        return CreateRendererProbe("ColorChart", root);
    }

    private static ProbeRecord BuildLinearGradients(PipelineContext ctx)
    {
        var root = new GameObject("LinearGradients");
        root.transform.position = new Vector3(-2.10f, 1.45f, 5.10f);

        var frame = CreateBundledPrimitive(ctx, PrimitiveType.Cube);
        frame.name = "PanelFrame";
        frame.transform.SetParent(root.transform, false);
        frame.transform.localPosition = new Vector3(0f, 0f, 0.04f);
        frame.transform.localScale = new Vector3(2.82f, 0.96f, 0.06f);
        frame.GetComponent<Renderer>().sharedMaterial = CreateLitMaterial(ctx, "Mat_GradientBorder", new Color(0.05f, 0.05f, 0.055f, 1f), 0f, 0.1f);

        const int w = 256;
        const int h = 64;
        var pixels = new Color32[w * h];
        for (int y = 0; y < h; y++)
        {
            int band = y / 16;
            for (int x = 0; x < w; x++)
            {
                byte v = (byte)x;
                if (band == 3) pixels[y * w + x] = new Color32(v, v, v, 255);
                else if (band == 2) pixels[y * w + x] = new Color32(v, 0, 0, 255);
                else if (band == 1) pixels[y * w + x] = new Color32(0, v, 0, 255);
                else pixels[y * w + x] = new Color32(0, 0, v, 255);
            }
        }

        var tex = SavePngTexture("tex_linear_gradients.png", w, h, pixels, false, FilterMode.Bilinear, TextureWrapMode.Clamp, false, false);
        var panel = CreateFacingQuad("LinearGradientsPanel", root.transform, 2.70f, 0.85f, "Mesh_LinearGradientsQuad");
        panel.GetComponent<Renderer>().sharedMaterial = CreateUnlitMaterial(ctx, "Mat_LinearGradients", Color.white, tex);

        return CreateRendererProbe("LinearGradients", root);
    }

    private static ProbeRecord BuildDielectricMaterials(PipelineContext ctx)
    {
        var root = new GameObject("DielectricMaterials");
        float[] xs = { -6.50f, -5.82f, -5.14f, -4.46f };
        float[] smoothness = { 0.15f, 0.45f, 0.75f, 0.95f };
        Color[] colors =
        {
            new Color(0.76f, 0.11f, 0.13f, 1f),
            new Color(0.10f, 0.30f, 0.80f, 1f),
            new Color(0.10f, 0.65f, 0.28f, 1f),
            new Color(0.50f, 0.50f, 0.50f, 1f)
        };
        string[] names = { "Crimson", "Cobalt", "Emerald", "Neutral" };

        for (int i = 0; i < 4; i++)
        {
            var sphere = CreateBundledPrimitive(ctx, PrimitiveType.Sphere);
            sphere.name = "Dielectric_" + names[i];
            sphere.transform.SetParent(root.transform, false);
            sphere.transform.position = new Vector3(xs[i], 0.28f, -0.55f);
            sphere.transform.localScale = Vector3.one * 0.56f;
            sphere.GetComponent<Renderer>().sharedMaterial = CreateLitMaterial(ctx, "Mat_Dielectric_" + names[i], colors[i], 0.0f, smoothness[i]);
        }

        return CreateRendererProbe("DielectricMaterials", root);
    }

    private static ProbeRecord BuildMetallicMaterials(PipelineContext ctx)
    {
        var root = new GameObject("MetallicMaterials");
        float[] xs = { -3.42f, -2.74f, -2.06f, -1.38f };
        float[] smoothness = { 0.85f, 0.70f, 0.90f, 0.45f };
        Color[] colors =
        {
            new Color(1.000f, 0.766f, 0.336f, 1f),
            new Color(0.955f, 0.637f, 0.538f, 1f),
            new Color(0.913f, 0.921f, 0.925f, 1f),
            new Color(0.560f, 0.570f, 0.580f, 1f)
        };
        string[] names = { "Gold", "Copper", "Aluminum", "DarkIron" };

        for (int i = 0; i < 4; i++)
        {
            var sphere = CreateBundledPrimitive(ctx, PrimitiveType.Sphere);
            sphere.name = "Metallic_" + names[i];
            sphere.transform.SetParent(root.transform, false);
            sphere.transform.position = new Vector3(xs[i], 0.28f, -0.55f);
            sphere.transform.localScale = Vector3.one * 0.56f;
            sphere.GetComponent<Renderer>().sharedMaterial = CreateLitMaterial(ctx, "Mat_Metallic_" + names[i], colors[i], 1.0f, smoothness[i]);
        }

        return CreateRendererProbe("MetallicMaterials", root);
    }

    private static ProbeRecord BuildMirrorSpheres(PipelineContext ctx)
    {
        var root = new GameObject("MirrorSpheres");
        float[] xs = { -0.30f, 0.56f };
        for (int i = 0; i < 2; i++)
        {
            var sphere = CreateBundledPrimitive(ctx, PrimitiveType.Sphere);
            sphere.name = "Mirror_" + i;
            sphere.transform.SetParent(root.transform, false);
            sphere.transform.position = new Vector3(xs[i], 0.35f, -0.55f);
            sphere.transform.localScale = Vector3.one * 0.70f;
            sphere.GetComponent<Renderer>().sharedMaterial = CreateLitMaterial(ctx, "Mat_Mirror_" + i, new Color(0.96f, 0.96f, 0.97f, 1f), 1.0f, 1.0f);
        }

        return CreateRendererProbe("MirrorSpheres", root);
    }

    private static ProbeRecord BuildRoughSurfaces(PipelineContext ctx)
    {
        var root = new GameObject("RoughSurfaces");
        float[] xs = { -2.22f, -1.66f, -1.10f, -0.54f, 0.02f };
        float[] smoothness = { 0.0f, 0.25f, 0.5f, 0.75f, 1.0f };
        for (int i = 0; i < 5; i++)
        {
            var sphere = CreateBundledPrimitive(ctx, PrimitiveType.Sphere);
            sphere.name = "Roughness_" + i;
            sphere.transform.SetParent(root.transform, false);
            sphere.transform.position = new Vector3(xs[i], 0.25f, 2.40f);
            sphere.transform.localScale = Vector3.one * 0.50f;
            sphere.GetComponent<Renderer>().sharedMaterial = CreateLitMaterial(
                ctx,
                "Mat_Roughness_" + i,
                new Color(0.5f, 0.5f, 0.5f, 1f),
                0.0f,
                smoothness[i]);
        }

        return CreateRendererProbe("RoughSurfaces", root);
    }

    private static ProbeRecord BuildAsymmetricNormalMaps(PipelineContext ctx)
    {
        var root = new GameObject("AsymmetricNormalMaps");
        root.transform.position = new Vector3(-6.10f, 0.85f, 2.40f);

        var frame = CreateBundledPrimitive(ctx, PrimitiveType.Cube);
        frame.name = "NormalFrame";
        frame.transform.SetParent(root.transform, false);
        frame.transform.localPosition = new Vector3(0f, 0f, 0.05f);
        frame.transform.localScale = new Vector3(1.52f, 1.52f, 0.08f);
        frame.GetComponent<Renderer>().sharedMaterial = CreateLitMaterial(ctx, "Mat_NormalFrame", new Color(0.14f, 0.14f, 0.16f, 1f), 0f, 0.2f);

        const int size = 128;
        var pixels = new Color32[size * size];
        for (int y = 0; y < size; y++)
        {
            float v = y / (float)(size - 1);
            for (int x = 0; x < size; x++)
            {
                float u = x / (float)(size - 1);
                Vector3 n = Vector3.forward;

                if (u < 0.34f)
                {
                    n = new Vector3(0.72f, 0.0f, 0.69f);
                }
                if (v > 0.78f)
                {
                    n = Vector3.Normalize(n + new Vector3(0f, 0.68f, 0f));
                }
                else if (v < 0.22f)
                {
                    n = Vector3.Normalize(n + new Vector3(0f, -0.68f, 0f));
                }

                float px = u - 0.68f;
                float py = v - 0.62f;
                if (Mathf.Abs(px) < 0.22f && Mathf.Abs(py) < 0.20f)
                {
                    if (Mathf.Abs(px) * 0.9f > Mathf.Abs(py))
                    {
                        n = px > 0f ? new Vector3(0.80f, 0.08f, 0.59f) : new Vector3(-0.62f, 0.10f, 0.77f);
                    }
                    else
                    {
                        n = py > 0f ? new Vector3(0.12f, 0.82f, 0.55f) : new Vector3(-0.10f, -0.74f, 0.66f);
                    }
                }

                n.Normalize();
                byte r = (byte)Mathf.Clamp(Mathf.RoundToInt((n.x * 0.5f + 0.5f) * 255f), 0, 255);
                byte g = (byte)Mathf.Clamp(Mathf.RoundToInt((n.y * 0.5f + 0.5f) * 255f), 0, 255);
                byte b = (byte)Mathf.Clamp(Mathf.RoundToInt((n.z * 0.5f + 0.5f) * 255f), 0, 255);
                pixels[y * size + x] = new Color32(r, g, b, 255);
            }
        }

        var normalTex = SavePngTexture("tex_asymmetric_normal.png", size, size, pixels, false, FilterMode.Bilinear, TextureWrapMode.Clamp, true, false);
        var mat = CreateLitMaterial(ctx, "Mat_AsymmetricNormal", new Color(0.68f, 0.68f, 0.70f, 1f), 0.0f, 0.55f);
        AssignNormalMap(ctx, mat, normalTex, 1.0f);

        var quad = CreateFacingQuad("AsymmetricNormalQuad", root.transform, 1.40f, 1.40f, "Mesh_AsymmetricNormalQuad");
        quad.GetComponent<Renderer>().sharedMaterial = mat;

        return CreateRendererProbe("AsymmetricNormalMaps", root);
    }

    private static ProbeRecord BuildHdrEmissiveMaterials(PipelineContext ctx)
    {
        var root = new GameObject("HdrEmissiveMaterials");
        float[] xs = { -4.55f, -3.85f, -3.15f };
        string[] names = { "WarmWhite_1x", "CyanBlue_3x", "AmberOrange_7x" };
        Color[] emissionColors =
        {
            new Color(1.00f, 0.94f, 0.85f, 1f) * 1.0f,
            new Color(0.20f, 0.85f, 1.00f, 1f) * 3.0f,
            new Color(1.00f, 0.48f, 0.10f, 1f) * 7.0f
        };

        for (int i = 0; i < 3; i++)
        {
            var block = CreateBundledPrimitive(ctx, PrimitiveType.Cube);
            block.name = "Emissive_" + names[i];
            block.transform.SetParent(root.transform, false);
            block.transform.position = new Vector3(xs[i], 0.425f, 2.40f);
            block.transform.localScale = new Vector3(0.55f, 0.85f, 0.42f);

            var mat = CreateLitMaterial(ctx, "Mat_Emissive_" + names[i], new Color(0.08f, 0.08f, 0.09f, 1f), 0.0f, 0.35f);
            SetEmission(ctx, mat, emissionColors[i]);
            block.GetComponent<Renderer>().sharedMaterial = mat;
        }

        return CreateRendererProbe("HdrEmissiveMaterials", root);
    }

    private static ProbeRecord BuildGlass(PipelineContext ctx)
    {
        var root = new GameObject("Glass");

        const int size = 128;
        var checkerPixels = new Color32[size * size];
        for (int y = 0; y < size; y++)
        {
            int cy = y / 16;
            for (int x = 0; x < size; x++)
            {
                int cx = x / 16;
                bool white = ((cx + cy) & 1) == 0;
                checkerPixels[y * size + x] = white ? new Color32(238, 238, 242, 255) : new Color32(22, 24, 30, 255);
            }
        }
        var checkerTex = SavePngTexture("tex_glass_checkerboard.png", size, size, checkerPixels, true, FilterMode.Point, TextureWrapMode.Clamp, false, false);

        var backdrop = CreateFacingQuad("GlassCheckerBackdrop", root.transform, 1.30f, 1.10f, "Mesh_GlassBackdropQuad");
        backdrop.transform.position = new Vector3(1.45f, 0.80f, 3.05f);
        backdrop.GetComponent<Renderer>().sharedMaterial = CreateUnlitMaterial(ctx, "Mat_GlassBackdrop", Color.white, checkerTex);

        var glassMat = CreateTransparentMaterial(
            ctx,
            "Mat_Glass",
            new Color(0.86f, 0.94f, 1.0f, 0.22f),
            0.0f,
            0.96f,
            true);

        var pane = CreateBundledPrimitive(ctx, PrimitiveType.Cube);
        pane.name = "GlassPane";
        pane.transform.SetParent(root.transform, false);
        pane.transform.position = new Vector3(1.28f, 0.78f, 2.40f);
        pane.transform.localScale = new Vector3(0.95f, 0.82f, 0.06f);
        pane.GetComponent<Renderer>().sharedMaterial = glassMat;

        var sphere = CreateBundledPrimitive(ctx, PrimitiveType.Sphere);
        sphere.name = "GlassSphere";
        sphere.transform.SetParent(root.transform, false);
        sphere.transform.position = new Vector3(1.78f, 0.29f, 1.90f);
        sphere.transform.localScale = Vector3.one * 0.58f;
        sphere.GetComponent<Renderer>().sharedMaterial = glassMat;

        return CreateRendererProbe("Glass", root);
    }

    private static ProbeRecord BuildVegetation(PipelineContext ctx)
    {
        var root = new GameObject("Vegetation");
        root.transform.position = new Vector3(3.85f, 0.0f, 2.05f);

        const int size = 128;
        var albedo = new Color32[size * size];
        var normal = new Color32[size * size];

        Vector2[] leafCenters =
        {
            new Vector2(0.50f, 0.76f), new Vector2(0.28f, 0.56f), new Vector2(0.72f, 0.58f),
            new Vector2(0.32f, 0.30f), new Vector2(0.68f, 0.32f), new Vector2(0.50f, 0.44f)
        };
        float[] leafAngles = { 0f, 0.65f, -0.60f, 0.88f, -0.82f, 0.12f };

        for (int y = 0; y < size; y++)
        {
            float v = y / (float)(size - 1);
            for (int x = 0; x < size; x++)
            {
                float u = x / (float)(size - 1);
                bool inside = false;
                float shade = 0f;
                Vector3 n = Vector3.forward;

                if (Mathf.Abs(u - 0.5f) < 0.022f && v < 0.74f)
                {
                    inside = true;
                    shade = 0.2f;
                    n = new Vector3((u - 0.5f) * 14f, 0.1f, 0.9f).normalized;
                }

                for (int i = 0; i < leafCenters.Length; i++)
                {
                    Vector2 d = new Vector2(u, v) - leafCenters[i];
                    float ca = Mathf.Cos(leafAngles[i]);
                    float sa = Mathf.Sin(leafAngles[i]);
                    float lx = d.x * ca - d.y * sa;
                    float ly = d.x * sa + d.y * ca;
                    float ell = (lx * lx) / (0.11f * 0.11f) + (ly * ly) / (0.20f * 0.20f);
                    if (ell <= 1.0f)
                    {
                        inside = true;
                        float localShade = 0.55f + 0.45f * (1f - ell) + (i % 2 == 0 ? 0.08f : -0.06f);
                        if (localShade > shade)
                        {
                            shade = localShade;
                            n = new Vector3(lx * 3.8f, ly * 2.2f, 0.85f).normalized;
                        }
                    }
                }

                if (inside)
                {
                    byte r = (byte)Mathf.Clamp(Mathf.RoundToInt(42f * shade + 18f), 0, 255);
                    byte g = (byte)Mathf.Clamp(Mathf.RoundToInt(148f * shade + 30f), 0, 255);
                    byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(38f * shade + 12f), 0, 255);
                    albedo[y * size + x] = new Color32(r, g, b, 255);
                }
                else
                {
                    albedo[y * size + x] = new Color32(36, 92, 32, 0);
                }

                normal[y * size + x] = new Color32(
                    (byte)Mathf.Clamp(Mathf.RoundToInt((n.x * 0.5f + 0.5f) * 255f), 0, 255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt((n.y * 0.5f + 0.5f) * 255f), 0, 255),
                    (byte)Mathf.Clamp(Mathf.RoundToInt((n.z * 0.5f + 0.5f) * 255f), 0, 255),
                    255);
            }
        }

        var albedoTex = SavePngTexture("tex_foliage_albedo.png", size, size, albedo, true, FilterMode.Bilinear, TextureWrapMode.Clamp, false, true);
        var normalTex = SavePngTexture("tex_foliage_normal.png", size, size, normal, false, FilterMode.Bilinear, TextureWrapMode.Clamp, true, false);

        var mat = CreateCutoutMaterial(ctx, "Mat_FoliageCutout", albedoTex, 0.5f);
        AssignNormalMap(ctx, mat, normalTex, 0.85f);

        var mesh = BuildCrossedDoubleSidedCardsMesh(0.84f, 1.22f);
        AssetDatabase.CreateAsset(mesh, RootFolder + "/Mesh_CrossedFoliage.asset");

        var cards = new GameObject("FoliageCards");
        cards.transform.SetParent(root.transform, false);
        cards.AddComponent<MeshFilter>().sharedMesh = mesh;
        cards.AddComponent<MeshRenderer>().sharedMaterial = mat;

        return CreateRendererProbe("Vegetation", root);
    }

    private static ProbeRecord BuildOverlappingTransparencies(PipelineContext ctx)
    {
        var root = new GameObject("OverlappingTransparencies");

        var entries = new[]
        {
            new { Name = "Overlap_RedBack", Pos = new Vector3(2.52f, 0.65f, 2.75f), Color = new Color(0.95f, 0.18f, 0.18f, 0.55f) },
            new { Name = "Overlap_GreenMid", Pos = new Vector3(2.75f, 0.75f, 2.25f), Color = new Color(0.16f, 0.85f, 0.28f, 0.55f) },
            new { Name = "Overlap_BlueFront", Pos = new Vector3(2.98f, 0.85f, 1.75f), Color = new Color(0.18f, 0.42f, 0.96f, 0.55f) }
        };

        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var quad = CreateFacingQuad(e.Name, root.transform, 0.78f, 0.78f, "Mesh_" + e.Name);
            quad.transform.position = e.Pos;
            var mat = CreateTransparentMaterial(ctx, "Mat_" + e.Name, e.Color, 0.0f, 0.35f, false);
            quad.GetComponent<Renderer>().sharedMaterial = mat;
        }

        return CreateRendererProbe("OverlappingTransparencies", root);
    }

    private static ProbeRecord BuildTerrain(PipelineContext ctx)
    {
        const int size = 64;
        var grassPixels = new Color32[size * size];
        var grassNormal = new Color32[size * size];
        var rockPixels = new Color32[size * size];
        var rockNormal = new Color32[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float nx = x / (float)size * 2f * Mathf.PI;
                float ny = y / (float)size * 2f * Mathf.PI;
                float gWave = 0.5f + 0.25f * Mathf.Sin(nx * 3f) + 0.25f * Mathf.Cos(ny * 4f);
                grassPixels[y * size + x] = new Color32(
                    (byte)(52 + gWave * 28),
                    (byte)(118 + gWave * 52),
                    (byte)(36 + gWave * 18),
                    255);
                grassNormal[y * size + x] = new Color32(
                    (byte)(128 + Mathf.Cos(nx * 3f) * 32),
                    (byte)(128 - Mathf.Sin(ny * 4f) * 32),
                    245,
                    255);

                float rWave = 0.5f + 0.3f * Mathf.Sin(nx * 2f + ny * 3f) + 0.2f * Mathf.Cos(nx * 5f - ny * 2f);
                byte rv = (byte)(96 + rWave * 64);
                rockPixels[y * size + x] = new Color32((byte)(rv + 8), rv, (byte)(rv - 8), 255);
                rockNormal[y * size + x] = new Color32(
                    (byte)(128 + Mathf.Cos(nx * 2f + ny * 3f) * 48),
                    (byte)(128 + Mathf.Sin(nx * 5f - ny * 2f) * 44),
                    236,
                    255);
            }
        }

        var grassTex = SavePngTexture("tex_terrain_grass.png", size, size, grassPixels, true, FilterMode.Bilinear, TextureWrapMode.Repeat, false, false);
        var grassNrm = SavePngTexture("tex_terrain_grass_nrm.png", size, size, grassNormal, false, FilterMode.Bilinear, TextureWrapMode.Repeat, true, false);
        var rockTex = SavePngTexture("tex_terrain_rock.png", size, size, rockPixels, true, FilterMode.Bilinear, TextureWrapMode.Repeat, false, false);
        var rockNrm = SavePngTexture("tex_terrain_rock_nrm.png", size, size, rockNormal, false, FilterMode.Bilinear, TextureWrapMode.Repeat, true, false);

        var layerGrass = new TerrainLayer
        {
            name = "Layer_Grass",
            diffuseTexture = grassTex,
            normalMapTexture = grassNrm,
            tileSize = new Vector2(1.5f, 1.5f),
            metallic = 0f,
            smoothness = 0.18f
        };
        AssetDatabase.CreateAsset(layerGrass, RootFolder + "/TerrainLayer_Grass.terrainlayer");

        var layerRock = new TerrainLayer
        {
            name = "Layer_Rock",
            diffuseTexture = rockTex,
            normalMapTexture = rockNrm,
            tileSize = new Vector2(1.8f, 1.8f),
            metallic = 0.05f,
            smoothness = 0.32f
        };
        AssetDatabase.CreateAsset(layerRock, RootFolder + "/TerrainLayer_Rock.terrainlayer");

        var td = new TerrainData { name = "VisualReferenceTerrainData" };
        AssetDatabase.CreateAsset(td, RootFolder + "/VisualReferenceTerrainData.asset");
        td.heightmapResolution = 33;
        td.size = new Vector3(4.0f, 0.9f, 4.0f);

        var heights = new float[33, 33];
        for (int y = 0; y < 33; y++)
        {
            float v = y / 32f;
            for (int x = 0; x < 33; x++)
            {
                float u = x / 32f;
                float hillA = 0.72f * Mathf.Exp(-((u - 0.32f) * (u - 0.32f) + (v - 0.68f) * (v - 0.68f)) * 9.0f);
                float hillB = 0.88f * Mathf.Exp(-((u - 0.74f) * (u - 0.74f) + (v - 0.56f) * (v - 0.56f)) * 12.0f);
                float ridge = 0.24f * Mathf.Sin(u * Mathf.PI) * Mathf.Sin(v * Mathf.PI);
                heights[y, x] = Mathf.Clamp01(0.05f + hillA + hillB + ridge);
            }
        }
        td.SetHeights(0, 0, heights);
        td.terrainLayers = new[] { layerGrass, layerRock };
        td.alphamapResolution = 32;
        td.baseMapResolution = 32;

        var alphamap = new float[32, 32, 2];
        for (int y = 0; y < 32; y++)
        {
            float ny = y / 31f;
            for (int x = 0; x < 32; x++)
            {
                float nx = x / 31f;
                float h = td.GetInterpolatedHeight(nx, ny) / td.size.y;
                float steep = td.GetSteepness(nx, ny) / 90f;
                float rockWeight = Mathf.Clamp01((h - 0.38f) * 2.4f + steep * 1.6f);
                alphamap[y, x, 0] = 1f - rockWeight;
                alphamap[y, x, 1] = rockWeight;
            }
        }
        td.SetAlphamaps(0, 0, alphamap);
        EditorUtility.SetDirty(td);

        var go = new GameObject("Terrain");
        go.transform.position = new Vector3(3.55f, 0.0f, 3.60f);
        var terrain = go.AddComponent<Terrain>();
        terrain.terrainData = td;
        var terrainMat = new Material(ctx.TerrainShader) { name = "Mat_Terrain" };
        AssetDatabase.CreateAsset(terrainMat, RootFolder + "/Mat_Terrain.mat");
        terrain.materialTemplate = terrainMat;
        go.AddComponent<TerrainCollider>().terrainData = td;

        return new ProbeRecord
        {
            Name = "Terrain",
            Root = go,
            BoundsAccessor = () =>
            {
                Vector3 min = go.transform.position;
                Vector3 max = min + td.size;
                var b = new Bounds();
                b.SetMinMax(min, max);
                return b;
            }
        };
    }

    private static ParticleSystem BuildParticles(PipelineContext ctx, Dictionary<string, ProbeRecord> probes)
    {
        const int size = 64;
        var pixels = new Color32[size * size];
        for (int y = 0; y < size; y++)
        {
            float dy = (y / (float)(size - 1)) * 2f - 1f;
            for (int x = 0; x < size; x++)
            {
                float dx = (x / (float)(size - 1)) * 2f - 1f;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                float a = Mathf.Clamp01(1f - r);
                a = a * a;
                pixels[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
            }
        }

        var spriteTex = SavePngTexture("tex_particle_soft.png", size, size, pixels, true, FilterMode.Bilinear, TextureWrapMode.Clamp, false, true);
        var mat = CreateParticleMaterial(ctx, "Mat_Particles", spriteTex);

        var go = new GameObject("Particles");
        go.transform.position = new Vector3(5.05f, 0.08f, 1.55f);
        go.transform.rotation = Quaternion.Euler(-90f, 0f, 0f);

        var ps = go.AddComponent<ParticleSystem>();
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        ps.useAutoRandomSeed = false;
        ps.randomSeed = 1337u;

        var main = ps.main;
        main.loop = true;
        main.playOnAwake = true;
        main.duration = 2.0f;
        main.startLifetime = 1.6f;
        main.startSpeed = 1.25f;
        main.startSize = 0.28f;
        main.maxParticles = 24;
        main.simulationSpace = ParticleSystemSimulationSpace.Local;

        var emission = ps.emission;
        emission.enabled = true;
        emission.rateOverTime = 15.0f;

        var shape = ps.shape;
        shape.enabled = true;
        shape.shapeType = ParticleSystemShapeType.Cone;
        shape.angle = 20f;
        shape.radius = 0.14f;

        var colorOverLifetime = ps.colorOverLifetime;
        colorOverLifetime.enabled = true;
        var gradient = new Gradient();
        gradient.SetKeys(
            new[]
            {
                new GradientColorKey(new Color(1.0f, 0.45f, 0.08f), 0.0f),
                new GradientColorKey(new Color(0.12f, 0.88f, 1.0f), 1.0f)
            },
            new[]
            {
                new GradientAlphaKey(0.95f, 0.0f),
                new GradientAlphaKey(0.85f, 0.7f),
                new GradientAlphaKey(0.0f, 1.0f)
            });
        colorOverLifetime.color = gradient;

        var psRenderer = go.GetComponent<ParticleSystemRenderer>();
        psRenderer.sharedMaterial = mat;
        psRenderer.renderMode = ParticleSystemRenderMode.Billboard;

        probes["Particles"] = new ProbeRecord
        {
            Name = "Particles",
            Root = go,
            BoundsAccessor = () => new Bounds(new Vector3(5.05f, 1.0f, 1.55f), new Vector3(1.15f, 2.0f, 1.15f))
        };
        return ps;
    }

    private static CharacterRuntimeState BuildAnimatedCharacter(PipelineContext ctx, Dictionary<string, ProbeRecord> probes)
    {
        var root = new GameObject("AnimatedCharacters");
        root.transform.position = new Vector3(6.65f, 0.0f, 1.45f);

        var pelvis = CreateBone("Pelvis", root.transform, new Vector3(0f, 0.72f, 0f));
        var spine = CreateBone("Spine", pelvis, new Vector3(0f, 0.44f, 0f));
        var arm = CreateBone("Arm", spine, new Vector3(0.28f, 0.24f, 0f));

        var skinGo = new GameObject("CharacterBody");
        skinGo.transform.SetParent(root.transform, false);

        var smr = skinGo.AddComponent<SkinnedMeshRenderer>();
        smr.bones = new[] { pelvis, spine, arm };
        smr.rootBone = pelvis;
        smr.quality = SkinQuality.Bone4;

        var mesh = BuildArticulatedCharacterMesh(smr.bones, skinGo.transform);
        AssetDatabase.CreateAsset(mesh, RootFolder + "/Mesh_VisualReferenceCharacter.asset");
        smr.sharedMesh = mesh;
        smr.localBounds = new Bounds(new Vector3(0.08f, 0.95f, 0f), new Vector3(1.6f, 2.2f, 1.2f));

        var bodyMat = CreateLitMaterial(ctx, "Mat_CharacterBody", new Color(0.20f, 0.56f, 0.86f, 1f), 0.15f, 0.55f);
        smr.sharedMaterial = bodyMat;

        var clip = new AnimationClip { name = "VisualReferenceCharacterPose", frameRate = 24f };
        Quaternion expectedSpine = Quaternion.Euler(12f, 0f, 20f);
        Quaternion expectedArm = Quaternion.Euler(-70f, 0f, -24f);

        SetQuaternionCurve(clip, "Pelvis/Spine", Quaternion.identity, expectedSpine);
        SetQuaternionCurve(clip, "Pelvis/Spine/Arm", Quaternion.identity, expectedArm);
        AssetDatabase.CreateAsset(clip, RootFolder + "/VisualReferenceCharacterPose.anim");

        string controllerPath = RootFolder + "/VisualReferenceCharacter.controller";
        var controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
        var stateMachine = controller.layers[0].stateMachine;
        var state = stateMachine.AddState("Pose");
        state.motion = clip;
        stateMachine.defaultState = state;
        EditorUtility.SetDirty(controller);

        var animator = root.AddComponent<Animator>();
        animator.runtimeAnimatorController = controller;
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;

        var runtime = new CharacterRuntimeState
        {
            Root = root,
            Animator = animator,
            Renderer = smr,
            Clip = clip,
            Spine = spine,
            Arm = arm,
            ExpectedArmRotation = expectedArm
        };

        probes["AnimatedCharacters"] = new ProbeRecord
        {
            Name = "AnimatedCharacters",
            Root = root,
            BoundsAccessor = () =>
            {
                if (runtime.ProxyRenderer != null)
                {
                    return runtime.ProxyRenderer.bounds;
                }
                return smr.bounds;
            }
        };

        return runtime;
    }

    private static Transform CreateBone(string name, Transform parent, Vector3 localPos)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = localPos;
        return go.transform;
    }

    private static void SetQuaternionCurve(AnimationClip clip, string path, Quaternion start, Quaternion peak)
    {
        var times = new[] { 0.0f, 0.25f, 0.5f, 0.75f, 1.0f };
        var rots = new[]
        {
            start,
            Quaternion.Slerp(start, peak, 0.5f),
            peak,
            Quaternion.Slerp(start, peak, 0.5f),
            start
        };

        var cx = new AnimationCurve();
        var cy = new AnimationCurve();
        var cz = new AnimationCurve();
        var cw = new AnimationCurve();

        for (int i = 0; i < times.Length; i++)
        {
            cx.AddKey(times[i], rots[i].x);
            cy.AddKey(times[i], rots[i].y);
            cz.AddKey(times[i], rots[i].z);
            cw.AddKey(times[i], rots[i].w);
        }

        foreach (var curve in new[] { cx, cy, cz, cw })
        {
            for (int i = 0; i < curve.length; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
                AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
            }
        }

        AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(Transform), "m_LocalRotation.x"), cx);
        AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(Transform), "m_LocalRotation.y"), cy);
        AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(Transform), "m_LocalRotation.z"), cz);
        AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(Transform), "m_LocalRotation.w"), cw);
    }

    private static Mesh BuildArticulatedCharacterMesh(Transform[] bones, Transform meshTransform)
    {
        var vertices = new List<Vector3>();
        var normals = new List<Vector3>();
        var tangents = new List<Vector4>();
        var uvs = new List<Vector2>();
        var weights = new List<BoneWeight>();
        var indices = new List<int>();

        AppendBox(vertices, normals, tangents, uvs, weights, indices, new Vector3(-0.12f, 0.36f, 0f), new Vector3(0.16f, 0.72f, 0.18f), 0);
        AppendBox(vertices, normals, tangents, uvs, weights, indices, new Vector3(0.12f, 0.36f, 0f), new Vector3(0.16f, 0.72f, 0.18f), 0);
        AppendBox(vertices, normals, tangents, uvs, weights, indices, new Vector3(0f, 0.80f, 0f), new Vector3(0.42f, 0.24f, 0.24f), 0);
        AppendBox(vertices, normals, tangents, uvs, weights, indices, new Vector3(0f, 1.18f, 0f), new Vector3(0.44f, 0.56f, 0.26f), 1);
        AppendBox(vertices, normals, tangents, uvs, weights, indices, new Vector3(0f, 1.62f, 0f), new Vector3(0.28f, 0.28f, 0.28f), 1);
        AppendBox(vertices, normals, tangents, uvs, weights, indices, new Vector3(-0.32f, 1.18f, 0f), new Vector3(0.14f, 0.48f, 0.16f), 1);
        AppendBox(vertices, normals, tangents, uvs, weights, indices, new Vector3(0.35f, 1.18f, 0f), new Vector3(0.14f, 0.50f, 0.16f), 2);

        var mesh = new Mesh { name = "VisualReferenceCharacterMesh" };
        mesh.SetVertices(vertices);
        mesh.SetNormals(normals);
        mesh.SetTangents(tangents);
        mesh.SetUVs(0, uvs);
        mesh.SetTriangles(indices, 0);
        mesh.boneWeights = weights.ToArray();
        mesh.bindposes = bones.Select(b => b.worldToLocalMatrix * meshTransform.localToWorldMatrix).ToArray();
        mesh.RecalculateBounds();
        return mesh;
    }

    private static void AppendBox(
        List<Vector3> vertices,
        List<Vector3> normals,
        List<Vector4> tangents,
        List<Vector2> uvs,
        List<BoneWeight> weights,
        List<int> indices,
        Vector3 center,
        Vector3 size,
        int boneIndex)
    {
        Vector3 h = size * 0.5f;
        var faces = new[]
        {
            new { N = Vector3.back, T = new Vector4(1, 0, 0, -1), A = new Vector3(-h.x, -h.y, -h.z), B = new Vector3(-h.x, h.y, -h.z), C = new Vector3(h.x, h.y, -h.z), D = new Vector3(h.x, -h.y, -h.z) },
            new { N = Vector3.forward, T = new Vector4(-1, 0, 0, -1), A = new Vector3(h.x, -h.y, h.z), B = new Vector3(h.x, h.y, h.z), C = new Vector3(-h.x, h.y, h.z), D = new Vector3(-h.x, -h.y, h.z) },
            new { N = Vector3.left, T = new Vector4(0, 0, -1, -1), A = new Vector3(-h.x, -h.y, h.z), B = new Vector3(-h.x, h.y, h.z), C = new Vector3(-h.x, h.y, -h.z), D = new Vector3(-h.x, -h.y, -h.z) },
            new { N = Vector3.right, T = new Vector4(0, 0, 1, -1), A = new Vector3(h.x, -h.y, -h.z), B = new Vector3(h.x, h.y, -h.z), C = new Vector3(h.x, h.y, h.z), D = new Vector3(h.x, -h.y, h.z) },
            new { N = Vector3.up, T = new Vector4(1, 0, 0, -1), A = new Vector3(-h.x, h.y, -h.z), B = new Vector3(-h.x, h.y, h.z), C = new Vector3(h.x, h.y, h.z), D = new Vector3(h.x, h.y, -h.z) },
            new { N = Vector3.down, T = new Vector4(1, 0, 0, -1), A = new Vector3(-h.x, -h.y, h.z), B = new Vector3(-h.x, -h.y, -h.z), C = new Vector3(h.x, -h.y, -h.z), D = new Vector3(h.x, -h.y, h.z) }
        };

        var bw = new BoneWeight { boneIndex0 = boneIndex, weight0 = 1.0f };
        foreach (var f in faces)
        {
            int start = vertices.Count;
            vertices.Add(center + f.A);
            vertices.Add(center + f.B);
            vertices.Add(center + f.C);
            vertices.Add(center + f.D);
            for (int k = 0; k < 4; k++)
            {
                normals.Add(f.N);
                tangents.Add(f.T);
                weights.Add(bw);
            }
            uvs.Add(new Vector2(0f, 0f));
            uvs.Add(new Vector2(0f, 1f));
            uvs.Add(new Vector2(1f, 1f));
            uvs.Add(new Vector2(1f, 0f));
            indices.Add(start);
            indices.Add(start + 1);
            indices.Add(start + 2);
            indices.Add(start);
            indices.Add(start + 2);
            indices.Add(start + 3);
        }
    }

    private static void ActivateDeterministicAnimationAndParticles(CharacterRuntimeState characterState, ParticleSystem ps)
    {
        if (characterState != null)
        {
            characterState.Graph = PlayableGraph.Create("VisualReferencePoseGraph");
            characterState.Graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var output = AnimationPlayableOutput.Create(characterState.Graph, "CharacterPose", characterState.Animator);
            characterState.Playable = AnimationClipPlayable.Create(characterState.Graph, characterState.Clip);
            output.SetSourcePlayable(characterState.Playable);
            characterState.Graph.Play();
            characterState.Playable.SetTime(AnimationCaptureTime);
            characterState.Graph.Evaluate(0f);

            float armDelta = Quaternion.Angle(characterState.Arm.localRotation, characterState.ExpectedArmRotation);
            if (armDelta > 2f)
            {
                throw new InvalidOperationException(
                    $"VISUAL_REFERENCE_ERROR Animated character arm pose mismatch at t={AnimationCaptureTime}: delta={armDelta:F2} deg");
            }

            characterState.BakedMesh = new Mesh { name = "TempSampledPose" };
            characterState.Renderer.BakeMesh(characterState.BakedMesh);

            var proxy = new GameObject("TempSampledPoseProxy");
            proxy.transform.SetPositionAndRotation(characterState.Renderer.transform.position, characterState.Renderer.transform.rotation);
            proxy.transform.localScale = characterState.Renderer.transform.lossyScale;
            proxy.AddComponent<MeshFilter>().sharedMesh = characterState.BakedMesh;
            var proxyRenderer = proxy.AddComponent<MeshRenderer>();
            proxyRenderer.sharedMaterials = characterState.Renderer.sharedMaterials;

            characterState.Renderer.enabled = false;
            characterState.ProxyObject = proxy;
            characterState.ProxyRenderer = proxyRenderer;
        }

        if (ps != null)
        {
            ps.Simulate(ParticleSimulationTime, true, true, true);
            ps.Pause(true);
        }
    }

    private static void CleanupTemporaryAnimationProxy(CharacterRuntimeState characterState)
    {
        if (characterState == null) return;
        if (characterState.Renderer != null)
        {
            characterState.Renderer.enabled = true;
        }
        if (characterState.ProxyObject != null)
        {
            UnityEngine.Object.DestroyImmediate(characterState.ProxyObject);
            characterState.ProxyObject = null;
            characterState.ProxyRenderer = null;
        }
        if (characterState.BakedMesh != null)
        {
            UnityEngine.Object.DestroyImmediate(characterState.BakedMesh);
            characterState.BakedMesh = null;
        }
        if (characterState.Graph.IsValid())
        {
            characterState.Graph.Destroy();
        }
        if (characterState.Spine != null)
        {
            characterState.Spine.localRotation = Quaternion.identity;
        }
        if (characterState.Arm != null)
        {
            characterState.Arm.localRotation = Quaternion.identity;
        }
    }

    private static void ResetParticles(ParticleSystem ps)
    {
        if (ps != null)
        {
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        }
    }

    private static Canvas BuildWorldSpaceUi(PipelineContext ctx, Dictionary<string, ProbeRecord> probes)
    {
        Type imageType = FindType("UnityEngine.UI.Image");
        if (imageType == null)
        {
            throw new InvalidOperationException(
                "VISUAL_REFERENCE_ERROR UnityEngine.UI.Image was not found. Ensure com.unity.ugui is installed in Packages/manifest.json.");
        }

        var go = new GameObject("WorldSpaceUi3D");
        go.transform.position = new Vector3(2.35f, 1.45f, 5.15f);
        go.transform.localScale = Vector3.one * 0.01f;

        var canvas = go.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        var rootRect = go.GetComponent<RectTransform>();
        rootRect.sizeDelta = new Vector2(240f, 140f);

        CreateUiPanel(imageType, "Background", go.transform, Vector2.zero, new Vector2(240f, 140f), new Color(0.06f, 0.10f, 0.18f, 1.0f));
        CreateUiPanel(imageType, "HeaderBar", go.transform, new Vector2(0f, 57f), new Vector2(240f, 26f), new Color(0.08f, 0.78f, 0.94f, 1.0f));
        CreateUiPanel(imageType, "StatusOk", go.transform, new Vector2(-68f, 8f), new Vector2(46f, 46f), new Color(0.14f, 0.80f, 0.34f, 1.0f));
        CreateUiPanel(imageType, "StatusWarn", go.transform, new Vector2(0f, 8f), new Vector2(46f, 46f), new Color(0.96f, 0.68f, 0.10f, 1.0f));
        CreateUiPanel(imageType, "StatusAlert", go.transform, new Vector2(68f, 8f), new Vector2(46f, 46f), new Color(0.92f, 0.24f, 0.26f, 1.0f));
        CreateUiPanel(imageType, "MarkerA", go.transform, new Vector2(-72f, -44f), new Vector2(56f, 20f), new Color(0.95f, 0.96f, 0.98f, 1.0f));
        CreateUiPanel(imageType, "MarkerB", go.transform, new Vector2(0f, -44f), new Vector2(56f, 20f), new Color(0.98f, 0.86f, 0.18f, 1.0f));
        CreateUiPanel(imageType, "MarkerC", go.transform, new Vector2(72f, -44f), new Vector2(56f, 20f), new Color(0.90f, 0.22f, 0.86f, 1.0f));

        probes["WorldSpaceUi3D"] = new ProbeRecord
        {
            Name = "WorldSpaceUi3D",
            Root = go,
            BoundsAccessor = () =>
            {
                var corners = new Vector3[4];
                rootRect.GetWorldCorners(corners);
                var b = new Bounds(corners[0], Vector3.zero);
                for (int i = 1; i < 4; i++) b.Encapsulate(corners[i]);
                b.Expand(new Vector3(0f, 0f, 0.04f));
                return b;
            }
        };

        return canvas;
    }

    private static void CreateUiPanel(Type imageType, string name, Transform parent, Vector2 anchoredPos, Vector2 size, Color color)
    {
        var panel = new GameObject(name);
        panel.transform.SetParent(parent, false);
        var rt = panel.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0.5f, 0.5f);
        rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = anchoredPos;
        rt.sizeDelta = size;
        var img = panel.AddComponent(imageType);
        SetMemberOrSerializedProperty(img, new[] { "color" }, color);
        SetMemberOrSerializedProperty(img, new[] { "raycastTarget" }, false);
    }

    private static List<ViewSpec> BuildViewSpecs()
    {
        return new List<ViewSpec>
        {
            new ViewSpec
            {
                Name = "OverviewMain",
                Position = new Vector3(0.20f, 4.45f, -12.60f),
                Target = new Vector3(0.20f, 0.95f, 2.50f),
                FieldOfView = 42f,
                IncludedProbes = new[]
                {
                    "ColorChart", "LinearGradients", "DielectricMaterials", "MetallicMaterials",
                    "MirrorSpheres", "RoughSurfaces", "AsymmetricNormalMaps", "HdrEmissiveMaterials",
                    "Glass", "Vegetation", "OverlappingTransparencies", "Terrain",
                    "Particles", "AnimatedCharacters", "WorldSpaceUi3D"
                }
            },
            new ViewSpec
            {
                Name = "CloseupColorMaterials",
                Position = new Vector3(-3.00f, 2.25f, -7.80f),
                Target = new Vector3(-3.00f, 0.85f, 2.00f),
                FieldOfView = 42f,
                IncludedProbes = new[]
                {
                    "ColorChart", "LinearGradients", "DielectricMaterials", "MetallicMaterials",
                    "MirrorSpheres", "RoughSurfaces", "AsymmetricNormalMaps", "HdrEmissiveMaterials"
                }
            },
            new ViewSpec
            {
                Name = "CloseupTransparencyUi",
                Position = new Vector3(2.45f, 1.65f, -2.55f),
                Target = new Vector3(2.45f, 0.95f, 2.40f),
                FieldOfView = 42f,
                IncludedProbes = new[]
                {
                    "Glass", "Vegetation", "OverlappingTransparencies", "WorldSpaceUi3D"
                }
            },
            new ViewSpec
            {
                Name = "CloseupTerrainParticlesChar",
                Position = new Vector3(5.55f, 2.35f, -3.50f),
                Target = new Vector3(5.55f, 0.95f, 3.00f),
                FieldOfView = 42f,
                IncludedProbes = new[]
                {
                    "Terrain", "Particles", "AnimatedCharacters"
                }
            }
        };
    }

    private static Camera CreateCamera(PipelineContext ctx, ViewSpec spec)
    {
        var go = new GameObject(spec.Name);
        go.transform.position = spec.Position;
        go.transform.LookAt(spec.Target, Vector3.up);
        var cam = go.AddComponent<Camera>();
        cam.fieldOfView = spec.FieldOfView;
        cam.nearClipPlane = 0.1f;
        cam.farClipPlane = 100.0f;
        cam.clearFlags = CameraClearFlags.Skybox;
        cam.backgroundColor = new Color(0.18f, 0.24f, 0.34f, 1f);
        cam.allowHDR = true;
        cam.allowMSAA = ctx.MsaaSamples > 1;
        cam.depthTextureMode = DepthTextureMode.Depth;
        cam.aspect = (float)ctx.Width / ctx.Height;

        if (ctx.IsUrp)
        {
            Type urpCamType = FindType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData");
            if (urpCamType != null)
            {
                var data = go.AddComponent(urpCamType);
                SetMemberOrSerializedProperty(data, new[] { "renderPostProcessing" }, true);
                SetMemberOrSerializedProperty(data, new[] { "renderShadows" }, true);
                SetMemberOrSerializedProperty(data, new[] { "antialiasing" }, 0);
            }
        }
        else if (ctx.IsHdrp)
        {
            Type hdrpCamType = FindType("UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData");
            if (hdrpCamType != null)
            {
                var data = go.AddComponent(hdrpCamType);
                SetMemberOrSerializedProperty(data, new[] { "clearColorMode" }, 0);
                SetMemberOrSerializedProperty(data, new[] { "volumeLayerMask" }, (LayerMask)(~0));
                SetMemberOrSerializedProperty(data, new[] { "antialiasing" }, 0);
            }
        }

        return cam;
    }

    private static string CaptureCameraToPng(Camera cam, int width, int height, ColorSpace colorSpace, string pngPath)
    {
        var rw = colorSpace == ColorSpace.Linear ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Default;
        var rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, rw)
        {
            antiAliasing = 1,
            useMipMap = false,
            autoGenerateMips = false
        };
        rt.Create();

        var previousActive = RenderTexture.active;
        var previousTarget = cam.targetTexture;
        bool previousAsyncCompilation = ShaderUtil.allowAsyncCompilation;
        var pixels = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
        try
        {
            ShaderUtil.allowAsyncCompilation = false;
            cam.targetTexture = rt;
            cam.Render();
            cam.Render();
            RenderTexture.active = rt;
            pixels.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            pixels.Apply(false, false);
            var rawPixels = pixels.GetPixels32();
            bool hasNonBlack = false;
            for (int p = 0; p < rawPixels.Length; p++)
            {
                if (rawPixels[p].r > 0 || rawPixels[p].g > 0 || rawPixels[p].b > 0)
                {
                    hasNonBlack = true;
                    break;
                }
            }
            if (!hasNonBlack)
            {
                throw new InvalidOperationException("VISUAL_REFERENCE_ERROR Captured frame is completely black for camera " + cam.gameObject.name);
            }
            byte[] png = pixels.EncodeToPNG();
            if (png == null || png.Length == 0)
            {
                throw new InvalidOperationException("EncodeToPNG returned empty bytes for " + cam.gameObject.name);
            }
            File.WriteAllBytes(pngPath, png);
            return ComputeSha256Hex(png);
        }
        finally
        {
            ShaderUtil.allowAsyncCompilation = previousAsyncCompilation;
            RenderTexture.active = previousActive;
            cam.targetTexture = previousTarget;
            rt.Release();
            UnityEngine.Object.DestroyImmediate(rt);
            UnityEngine.Object.DestroyImmediate(pixels);
        }
    }

    private static RegionOfInterest[] ComputeRegionsOfInterest(
        Camera cam,
        int width,
        int height,
        string[] includedProbes,
        Dictionary<string, ProbeRecord> probes)
    {
        var result = new List<RegionOfInterest>();
        foreach (var probeName in includedProbes)
        {
            if (!probes.TryGetValue(probeName, out var record)) continue;
            Bounds bounds = record.BoundsAccessor();
            Vector3 min = bounds.min;
            Vector3 max = bounds.max;

            float minX = float.PositiveInfinity;
            float maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity;
            float maxY = float.NegativeInfinity;
            bool anyInFront = false;

            for (int ix = 0; ix < 2; ix++)
            for (int iy = 0; iy < 2; iy++)
            for (int iz = 0; iz < 2; iz++)
            {
                Vector3 corner = new Vector3(
                    ix == 0 ? min.x : max.x,
                    iy == 0 ? min.y : max.y,
                    iz == 0 ? min.z : max.z);
                Vector3 vp = cam.WorldToViewportPoint(corner);
                if (vp.z > 0f)
                {
                    anyInFront = true;
                }

                float px = vp.x * width;
                float pyTopDown = (1f - vp.y) * height;
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (pyTopDown < minY) minY = pyTopDown;
                if (pyTopDown > maxY) maxY = pyTopDown;
            }

            if (!anyInFront)
            {
                continue;
            }

            int x0 = Mathf.Clamp(Mathf.FloorToInt(minX), 0, width);
            int y0 = Mathf.Clamp(Mathf.FloorToInt(minY), 0, height);
            int x1 = Mathf.Clamp(Mathf.CeilToInt(maxX), 0, width);
            int y1 = Mathf.Clamp(Mathf.CeilToInt(maxY), 0, height);

            result.Add(new RegionOfInterest
            {
                name = probeName,
                probeKind = probeName,
                x = x0,
                y = y0,
                width = Math.Max(0, x1 - x0),
                height = Math.Max(0, y1 - y0)
            });
        }
        return result.ToArray();
    }

    private static string BuildSceneBundle(string outDir)
    {
        var build = new AssetBundleBuild
        {
            assetBundleName = BundleFileName,
            assetNames = new[] { SceneAssetPath }
        };

        var manifest = BuildPipeline.BuildAssetBundles(
            outDir,
            new[] { build },
            BuildAssetBundleOptions.StrictMode |
            BuildAssetBundleOptions.ForceRebuildAssetBundle |
            BuildAssetBundleOptions.ChunkBasedCompression,
            BuildTarget.StandaloneWindows64);

        if (manifest == null)
        {
            throw new InvalidOperationException("VISUAL_REFERENCE_ERROR BuildPipeline.BuildAssetBundles returned null.");
        }

        string bundlePath = Path.Combine(outDir, BundleFileName);
        if (!File.Exists(bundlePath) || new FileInfo(bundlePath).Length == 0)
        {
            throw new InvalidOperationException("VISUAL_REFERENCE_ERROR Scene AssetBundle missing or empty: " + bundlePath);
        }
        return bundlePath;
    }

    private static QualityInfo ReadQualityInfo()
    {
        return new QualityInfo
        {
            shadowResolution = QualitySettings.shadowResolution.ToString(),
            shadowCascades = QualitySettings.shadowCascades,
            shadowDistance = QualitySettings.shadowDistance,
            antiAliasingSamples = QualitySettings.antiAliasing,
            pixelLightCount = QualitySettings.pixelLightCount,
            anisotropicFiltering = QualitySettings.anisotropicFiltering.ToString(),
            globalTextureMipmapLimit = ReadGlobalTextureMipmapLimit(),
            allowHdr = ReadAllowHdr()
        };
    }

    private static int ReadGlobalTextureMipmapLimit()
    {
        Type qualityType = typeof(QualitySettings);
        var globalProp = qualityType.GetProperty("globalTextureMipmapLimit", BindingFlags.Public | BindingFlags.Static);
        if (globalProp != null && globalProp.PropertyType == typeof(int) && globalProp.CanRead)
        {
            return (int)globalProp.GetValue(null, null);
        }

        var legacyProp = qualityType.GetProperty("masterTextureLimit", BindingFlags.Public | BindingFlags.Static);
        if (legacyProp != null && legacyProp.PropertyType == typeof(int) && legacyProp.CanRead)
        {
            return (int)legacyProp.GetValue(null, null);
        }

        return 0;
    }

    private static bool ReadAllowHdr()
    {
        var activePipeline = GraphicsSettings.defaultRenderPipeline;
        if (activePipeline != null)
        {
            var prop = activePipeline.GetType().GetProperty("supportsHDR", BindingFlags.Public | BindingFlags.Instance);
            if (prop != null && prop.PropertyType == typeof(bool) && prop.CanRead)
            {
                return (bool)prop.GetValue(activePipeline, null);
            }
        }
        return true;
    }

    private static CameraInfo ReadCameraInfo(Camera cam, PipelineContext ctx)
    {
        string gradingMode = null;
        if (ctx.IsUrp)
        {
            var pipeline = GraphicsSettings.currentRenderPipeline;
            var mode = pipeline.GetType().GetProperty("colorGradingMode")?.GetValue(pipeline);
            if (mode == null)
                throw new InvalidOperationException("Cannot capture URP without its active color grading mode.");
            gradingMode = mode.ToString();
        }
        return new CameraInfo
        {
            urpVersion = ctx.IsUrp ? ctx.PipelineVersion : null,
            urpColorGradingMode = gradingMode,
            name = cam.gameObject.name,
            position = ToFloat3(cam.transform.position),
            rotationEuler = ToFloat3(cam.transform.eulerAngles),
            forward = ToFloat3(cam.transform.forward),
            up = ToFloat3(cam.transform.up),
            fieldOfView = cam.fieldOfView,
            orthographic = cam.orthographic,
            orthographicSize = cam.orthographicSize,
            nearClip = cam.nearClipPlane,
            farClip = cam.farClipPlane,
            clearFlags = cam.clearFlags.ToString(),
            backgroundColor = ToFloat4(cam.backgroundColor),
            allowHdr = cam.allowHDR,
            allowMsaa = cam.allowMSAA
        };
    }

    private static LightingInfo ReadLightingInfo(List<LightEntry> lights)
    {
        string skyboxShaderName = RenderSettings.skybox != null && RenderSettings.skybox.shader != null
            ? RenderSettings.skybox.shader.name
            : "None";

        return new LightingInfo
        {
            ambientMode = RenderSettings.ambientMode.ToString(),
            ambientSkyColor = ToFloat4(RenderSettings.ambientSkyColor),
            ambientEquatorColor = ToFloat4(RenderSettings.ambientEquatorColor),
            ambientGroundColor = ToFloat4(RenderSettings.ambientGroundColor),
            ambientIntensity = RenderSettings.ambientIntensity,
            reflectionIntensity = RenderSettings.reflectionIntensity,
            skyboxShaderName = skyboxShaderName,
            lights = lights.ToArray()
        };
    }

    private static VolumeInfo ReadVolumeInfo(PipelineContext ctx)
    {
        var source = ctx.Volume ?? new VolumeInfo { tonemappingMode = "None" };
        return new VolumeInfo
        {
            hasVolume = source.hasVolume,
            tonemappingMode = source.tonemappingMode,
            bloomEnabled = source.bloomEnabled,
            bloomThreshold = source.bloomThreshold,
            bloomIntensity = source.bloomIntensity,
            bloomScatter = source.bloomScatter,
            postExposure = source.postExposure,
            contrast = source.contrast,
            saturation = source.saturation,
            vignetteIntensity = source.vignetteIntensity,
            fogEnabled = RenderSettings.fog,
            fogMode = RenderSettings.fogMode.ToString(),
            fogColor = ToFloat4(RenderSettings.fogColor),
            fogDensity = RenderSettings.fogDensity,
            fogStartDistance = RenderSettings.fogStartDistance,
            fogEndDistance = RenderSettings.fogEndDistance
        };
    }

    private static AnimationTimeInfo ReadAnimationTimeInfo(CharacterRuntimeState characterState)
    {
        AnimationClip clip = characterState != null ? characterState.Clip : null;
        return new AnimationTimeInfo
        {
            animationTimeSeconds = AnimationCaptureTime,
            particleSimulationTimeSeconds = ParticleSimulationTime,
            clipName = clip != null ? clip.name : null,
            frameRate = clip != null ? clip.frameRate : 0f
        };
    }

    private static float[] ToFloat3(Vector3 v)
    {
        return new[] { v.x, v.y, v.z };
    }

    private static float[] ToFloat4(Color c)
    {
        return new[] { c.r, c.g, c.b, c.a };
    }

    private static ProbeRecord CreateRendererProbe(string name, GameObject root)
    {
        return new ProbeRecord
        {
            Name = name,
            Root = root,
            BoundsAccessor = () =>
            {
                var renderers = root.GetComponentsInChildren<Renderer>();
                if (renderers.Length == 0) return new Bounds(root.transform.position, Vector3.one);
                Bounds b = renderers[0].bounds;
                for (int i = 1; i < renderers.Length; i++) b.Encapsulate(renderers[i].bounds);
                return b;
            }
        };
    }

    private static GameObject CreateFacingQuad(string name, Transform parent, float width, float height, string meshAssetName)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var mesh = BuildFacingQuadMesh(width, height, meshAssetName);
        AssetDatabase.CreateAsset(mesh, RootFolder + "/" + meshAssetName + ".asset");
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        go.AddComponent<MeshRenderer>();
        return go;
    }

    private static Mesh BuildFacingQuadMesh(float width, float height, string meshName)
    {
        float hw = width * 0.5f;
        float hh = height * 0.5f;
        var mesh = new Mesh { name = meshName };
        mesh.vertices = new[]
        {
            new Vector3(-hw, -hh, 0f),
            new Vector3(hw, -hh, 0f),
            new Vector3(hw, hh, 0f),
            new Vector3(-hw, hh, 0f)
        };
        mesh.normals = new[]
        {
            Vector3.back,
            Vector3.back,
            Vector3.back,
            Vector3.back
        };
        // Quad faces -Z with +U along +X and +V along +Y; in Unity LH space tangent.w = -1 aligns cross(N, T) * w with +Y.
        mesh.tangents = new[]
        {
            new Vector4(1f, 0f, 0f, -1f),
            new Vector4(1f, 0f, 0f, -1f),
            new Vector4(1f, 0f, 0f, -1f),
            new Vector4(1f, 0f, 0f, -1f)
        };
        mesh.uv = new[]
        {
            new Vector2(0f, 0f),
            new Vector2(1f, 0f),
            new Vector2(1f, 1f),
            new Vector2(0f, 1f)
        };
        mesh.triangles = new[] { 0, 3, 2, 0, 2, 1 };
        mesh.RecalculateBounds();
        return mesh;
    }

    private static Mesh BuildCrossedDoubleSidedCardsMesh(float width, float height)
    {
        float hw = width * 0.5f;
        var vertices = new List<Vector3>();
        var normals = new List<Vector3>();
        var tangents = new List<Vector4>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();

        float[] yawAngles = { 0f, 60f, 120f };
        foreach (float yaw in yawAngles)
        {
            Quaternion rot = Quaternion.Euler(0f, yaw, 0f);
            Vector3 p0 = rot * new Vector3(-hw, 0f, 0f);
            Vector3 p1 = rot * new Vector3(hw, 0f, 0f);
            Vector3 p2 = rot * new Vector3(hw, height, 0f);
            Vector3 p3 = rot * new Vector3(-hw, height, 0f);
            Vector3 n = rot * Vector3.back;
            Vector3 t = rot * Vector3.right;

            int frontStart = vertices.Count;
            vertices.AddRange(new[] { p0, p1, p2, p3 });
            normals.AddRange(new[] { n, n, n, n });
            tangents.AddRange(new[]
            {
                new Vector4(t.x, t.y, t.z, -1f),
                new Vector4(t.x, t.y, t.z, -1f),
                new Vector4(t.x, t.y, t.z, -1f),
                new Vector4(t.x, t.y, t.z, -1f)
            });
            uvs.AddRange(new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) });
            indices.AddRange(new[] { frontStart, frontStart + 3, frontStart + 2, frontStart, frontStart + 2, frontStart + 1 });

            int backStart = vertices.Count;
            vertices.AddRange(new[] { p0, p1, p2, p3 });
            normals.AddRange(new[] { -n, -n, -n, -n });
            tangents.AddRange(new[]
            {
                new Vector4(-t.x, -t.y, -t.z, -1f),
                new Vector4(-t.x, -t.y, -t.z, -1f),
                new Vector4(-t.x, -t.y, -t.z, -1f),
                new Vector4(-t.x, -t.y, -t.z, -1f)
            });
            uvs.AddRange(new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) });
            indices.AddRange(new[] { backStart, backStart + 2, backStart + 3, backStart, backStart + 1, backStart + 2 });
        }

        var mesh = new Mesh { name = "Mesh_CrossedFoliage" };
        mesh.SetVertices(vertices);
        mesh.SetNormals(normals);
        mesh.SetTangents(tangents);
        mesh.SetUVs(0, uvs);
        mesh.SetTriangles(indices, 0);
        mesh.RecalculateBounds();
        return mesh;
    }

    private static Material CreateLitMaterial(PipelineContext ctx, string name, Color color, float metallic, float smoothness)
    {
        var mat = new Material(ctx.LitShader) { name = name };
        SetAlbedoColor(ctx, mat, color);
        if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", metallic);
        if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", smoothness);
        if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", smoothness);
        ValidateHdrpMaterialIfNeeded(ctx, mat);
        AssetDatabase.CreateAsset(mat, RootFolder + "/" + name + ".mat");
        return mat;
    }

    private static Material CreateUnlitMaterial(PipelineContext ctx, string name, Color color, Texture2D texture)
    {
        var mat = new Material(ctx.UnlitShader) { name = name };
        if (ctx.IsBuiltIn)
        {
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", texture);
        }
        else if (ctx.IsUrp)
        {
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", texture);
        }
        else
        {
            if (mat.HasProperty("_UnlitColor")) mat.SetColor("_UnlitColor", color);
            if (mat.HasProperty("_UnlitColorMap")) mat.SetTexture("_UnlitColorMap", texture);
            ValidateHdrpMaterialIfNeeded(ctx, mat);
        }
        AssetDatabase.CreateAsset(mat, RootFolder + "/" + name + ".mat");
        return mat;
    }

    private static Material CreateCutoutMaterial(PipelineContext ctx, string name, Texture2D albedoTex, float cutoff)
    {
        var mat = new Material(ctx.LitShader) { name = name };
        SetAlbedoColor(ctx, mat, Color.white);
        SetAlbedoTexture(ctx, mat, albedoTex);
        if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
        if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.25f);
        if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.25f);

        if (ctx.IsBuiltIn)
        {
            mat.SetFloat("_Mode", 1f);
            mat.SetFloat("_Cutoff", cutoff);
            mat.SetOverrideTag("RenderType", "TransparentCutout");
            mat.SetInt("_SrcBlend", (int)BlendMode.One);
            mat.SetInt("_DstBlend", (int)BlendMode.Zero);
            mat.SetInt("_ZWrite", 1);
            mat.EnableKeyword("_ALPHATEST_ON");
            mat.DisableKeyword("_ALPHABLEND_ON");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            mat.renderQueue = (int)RenderQueue.AlphaTest;
        }
        else if (ctx.IsUrp)
        {
            mat.SetFloat("_Surface", 0f);
            mat.SetFloat("_AlphaClip", 1f);
            mat.SetFloat("_Cutoff", cutoff);
            mat.SetFloat("_Cull", 0f);
            mat.SetOverrideTag("RenderType", "TransparentCutout");
            mat.SetInt("_SrcBlend", (int)BlendMode.One);
            mat.SetInt("_DstBlend", (int)BlendMode.Zero);
            mat.SetInt("_ZWrite", 1);
            mat.EnableKeyword("_ALPHATEST_ON");
            mat.renderQueue = (int)RenderQueue.AlphaTest;
        }
        else
        {
            mat.SetFloat("_SurfaceType", 0f);
            mat.SetFloat("_AlphaCutoffEnable", 1f);
            mat.SetFloat("_AlphaCutoff", cutoff);
            mat.SetFloat("_DoubleSidedEnable", 1f);
            mat.SetFloat("_CullMode", 0f);
            mat.EnableKeyword("_ALPHATEST_ON");
            ValidateHdrpMaterialIfNeeded(ctx, mat);
        }

        AssetDatabase.CreateAsset(mat, RootFolder + "/" + name + ".mat");
        return mat;
    }

    private static Material CreateTransparentMaterial(
        PipelineContext ctx,
        string name,
        Color color,
        float metallic,
        float smoothness,
        bool premultipliedGlass)
    {
        var mat = new Material(ctx.LitShader) { name = name };
        SetAlbedoColor(ctx, mat, color);
        if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", metallic);
        if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", smoothness);
        if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", smoothness);

        if (ctx.IsBuiltIn)
        {
            mat.SetFloat("_Mode", premultipliedGlass ? 3f : 2f);
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.SetInt("_SrcBlend", (int)(premultipliedGlass ? BlendMode.One : BlendMode.SrcAlpha));
            mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            mat.SetInt("_ZWrite", 0);
            mat.DisableKeyword("_ALPHATEST_ON");
            if (premultipliedGlass)
            {
                mat.DisableKeyword("_ALPHABLEND_ON");
                mat.EnableKeyword("_ALPHAPREMULTIPLY_ON");
            }
            else
            {
                mat.EnableKeyword("_ALPHABLEND_ON");
                mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            }
            mat.renderQueue = (int)RenderQueue.Transparent;
        }
        else if (ctx.IsUrp)
        {
            mat.SetFloat("_Surface", 1f);
            mat.SetFloat("_Blend", premultipliedGlass ? 1f : 0f);
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.SetInt("_SrcBlend", (int)(premultipliedGlass ? BlendMode.One : BlendMode.SrcAlpha));
            mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            mat.SetInt("_ZWrite", 0);
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            if (premultipliedGlass) mat.EnableKeyword("_ALPHAPREMULTIPLY_ON");
            mat.renderQueue = (int)RenderQueue.Transparent;
        }
        else
        {
            mat.SetFloat("_SurfaceType", 1f);
            mat.SetFloat("_BlendMode", 0f);
            mat.SetFloat("_ZWrite", 0f);
            if (premultipliedGlass && mat.HasProperty("_EnableBlendModePreserveSpecularLighting"))
            {
                mat.SetFloat("_EnableBlendModePreserveSpecularLighting", 1f);
            }
            ValidateHdrpMaterialIfNeeded(ctx, mat);
        }

        AssetDatabase.CreateAsset(mat, RootFolder + "/" + name + ".mat");
        return mat;
    }

    private static Material CreateParticleMaterial(PipelineContext ctx, string name, Texture2D spriteTex)
    {
        var mat = new Material(ctx.ParticleShader) { name = name };
        if (ctx.IsHdrp)
        {
            if (mat.HasProperty("_UnlitColor")) mat.SetColor("_UnlitColor", Color.white);
            if (mat.HasProperty("_UnlitColorMap")) mat.SetTexture("_UnlitColorMap", spriteTex);
            if (mat.HasProperty("_SurfaceType")) mat.SetFloat("_SurfaceType", 1f);
            if (mat.HasProperty("_BlendMode")) mat.SetFloat("_BlendMode", 0f);
            if (mat.HasProperty("_DoubleSidedEnable")) mat.SetFloat("_DoubleSidedEnable", 1f);
            if (mat.HasProperty("_CullMode")) mat.SetFloat("_CullMode", 0f);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            ValidateHdrpMaterialIfNeeded(ctx, mat);
        }
        else
        {
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", spriteTex);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", spriteTex);
            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);
            if (mat.HasProperty("_Mode")) mat.SetFloat("_Mode", 2f);
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            mat.SetInt("_ZWrite", 0);
            mat.EnableKeyword("_ALPHABLEND_ON");
            mat.renderQueue = (int)RenderQueue.Transparent;
        }
        AssetDatabase.CreateAsset(mat, RootFolder + "/" + name + ".mat");
        return mat;
    }

    private static void SetAlbedoColor(PipelineContext ctx, Material mat, Color color)
    {
        if (ctx.IsBuiltIn && mat.HasProperty("_Color"))
        {
            mat.SetColor("_Color", color);
        }
        else if (mat.HasProperty("_BaseColor"))
        {
            mat.SetColor("_BaseColor", color);
        }
        else if (mat.HasProperty("_Color"))
        {
            mat.SetColor("_Color", color);
        }
    }

    private static void SetAlbedoTexture(PipelineContext ctx, Material mat, Texture2D tex)
    {
        if (ctx.IsBuiltIn && mat.HasProperty("_MainTex"))
        {
            mat.SetTexture("_MainTex", tex);
        }
        else if (ctx.IsUrp && mat.HasProperty("_BaseMap"))
        {
            mat.SetTexture("_BaseMap", tex);
        }
        else if (ctx.IsHdrp && mat.HasProperty("_BaseColorMap"))
        {
            mat.SetTexture("_BaseColorMap", tex);
        }
    }

    private static void AssignNormalMap(PipelineContext ctx, Material mat, Texture2D normalTex, float scale)
    {
        if (ctx.IsHdrp)
        {
            if (mat.HasProperty("_NormalMap")) mat.SetTexture("_NormalMap", normalTex);
            if (mat.HasProperty("_NormalScale")) mat.SetFloat("_NormalScale", scale);
            mat.EnableKeyword("_NORMALMAP");
            ValidateHdrpMaterialIfNeeded(ctx, mat);
        }
        else
        {
            if (mat.HasProperty("_BumpMap")) mat.SetTexture("_BumpMap", normalTex);
            if (mat.HasProperty("_BumpScale")) mat.SetFloat("_BumpScale", scale);
            mat.EnableKeyword("_NORMALMAP");
        }
    }

    private static void SetEmission(PipelineContext ctx, Material mat, Color linearHdrColor)
    {
        if (ctx.IsHdrp)
        {
            if (mat.HasProperty("_UseEmissiveIntensity")) mat.SetFloat("_UseEmissiveIntensity", 0f);
            if (mat.HasProperty("_EmissiveColor")) mat.SetColor("_EmissiveColor", linearHdrColor);
            if (mat.HasProperty("_EmissiveColorLDR")) mat.SetColor("_EmissiveColorLDR", linearHdrColor);
            ValidateHdrpMaterialIfNeeded(ctx, mat);
        }
        else
        {
            if (mat.HasProperty("_EmissionColor")) mat.SetColor("_EmissionColor", linearHdrColor);
            mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
            mat.EnableKeyword("_EMISSION");
        }
    }

    private static void ValidateHdrpMaterialIfNeeded(PipelineContext ctx, Material mat)
    {
        if (!ctx.IsHdrp) return;
        Type hdMaterialType = FindType("UnityEditor.Rendering.HighDefinition.HDMaterial");
        if (hdMaterialType == null) return;
        var validateMethod = hdMaterialType.GetMethod("ValidateMaterial", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Material) }, null);
        if (validateMethod != null)
        {
            validateMethod.Invoke(null, new object[] { mat });
        }
    }

    private static Texture2D SavePngTexture(
        string fileName,
        int width,
        int height,
        Color32[] pixels,
        bool sRgb,
        FilterMode filterMode,
        TextureWrapMode wrapMode,
        bool isNormalMap,
        bool alphaIsTransparency)
    {
        var tex = new Texture2D(width, height, TextureFormat.RGBA32, false, !sRgb);
        tex.SetPixels32(pixels);
        tex.Apply(false, false);

        string assetPath = RootFolder + "/" + fileName;
        File.WriteAllBytes(assetPath, tex.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(tex);
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

        var imp = (TextureImporter)AssetImporter.GetAtPath(assetPath);
        imp.textureType = isNormalMap ? TextureImporterType.NormalMap : TextureImporterType.Default;
        imp.sRGBTexture = !isNormalMap && sRgb;
        imp.mipmapEnabled = false;
        imp.filterMode = filterMode;
        imp.wrapMode = wrapMode;
        imp.npotScale = TextureImporterNPOTScale.None;
        imp.isReadable = true;
        imp.alphaIsTransparency = !isNormalMap && alphaIsTransparency;
        imp.textureCompression = TextureImporterCompression.Uncompressed;
        imp.SetPlatformTextureSettings(new TextureImporterPlatformSettings
        {
            name = "DefaultTexturePlatform",
            format = TextureImporterFormat.RGBA32,
            textureCompression = TextureImporterCompression.Uncompressed,
            maxTextureSize = Math.Max(256, Math.Max(width, height))
        });
        imp.SetPlatformTextureSettings(new TextureImporterPlatformSettings
        {
            name = "Standalone",
            overridden = true,
            format = TextureImporterFormat.RGBA32,
            textureCompression = TextureImporterCompression.Uncompressed,
            maxTextureSize = Math.Max(256, Math.Max(width, height))
        });
        imp.SaveAndReimport();

        var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
        if (imported == null)
        {
            throw new InvalidOperationException("Failed to import texture: " + assetPath);
        }
        return imported;
    }

    private static Type FindType(string fullName)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type t = asm.GetType(fullName, false);
            if (t != null)
            {
                return t;
            }
        }
        return null;
    }

    private static void SetMemberOrSerializedProperty(UnityEngine.Object target, string[] names, object value)
    {
        if (target == null || value == null) return;
        Type type = target.GetType();

        foreach (var name in names)
        {
            var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (prop != null && prop.CanWrite)
            {
                if (prop.PropertyType.IsInstanceOfType(value))
                {
                    prop.SetValue(target, value, null);
                    return;
                }
                if (prop.PropertyType.IsEnum && value is int intVal)
                {
                    prop.SetValue(target, Enum.ToObject(prop.PropertyType, intVal), null);
                    return;
                }
            }
        }

        foreach (var name in names)
        {
            var field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null)
            {
                if (field.FieldType.IsInstanceOfType(value))
                {
                    field.SetValue(target, value);
                    return;
                }
                if (field.FieldType.IsEnum && value is int intVal)
                {
                    field.SetValue(target, Enum.ToObject(field.FieldType, intVal));
                    return;
                }
            }
        }

        var so = new SerializedObject(target);
        bool changed = false;
        foreach (var name in names)
        {
            var sp = so.FindProperty(name);
            if (sp == null) continue;
            if (value is bool b && sp.propertyType == SerializedPropertyType.Boolean) { sp.boolValue = b; changed = true; break; }
            if (value is int i && (sp.propertyType == SerializedPropertyType.Integer || sp.propertyType == SerializedPropertyType.Enum)) { sp.intValue = i; changed = true; break; }
            if (value is float f && sp.propertyType == SerializedPropertyType.Float) { sp.floatValue = f; changed = true; break; }
            if (value is Color c && sp.propertyType == SerializedPropertyType.Color) { sp.colorValue = c; changed = true; break; }
            if (value is UnityEngine.Object uo && sp.propertyType == SerializedPropertyType.ObjectReference) { sp.objectReferenceValue = uo; changed = true; break; }
        }
        if (changed)
        {
            so.ApplyModifiedPropertiesWithoutUndo();
        }
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(filePath))
        {
            return BytesToHex(sha.ComputeHash(stream));
        }
    }

    private static string ComputeSha256Hex(byte[] data)
    {
        using (var sha = SHA256.Create())
        {
            return BytesToHex(sha.ComputeHash(data));
        }
    }

    private static string BytesToHex(byte[] bytes)
    {
        var chars = new char[bytes.Length * 2];
        const string hex = "0123456789abcdef";
        for (int i = 0; i < bytes.Length; i++)
        {
            chars[i * 2] = hex[bytes[i] >> 4];
            chars[i * 2 + 1] = hex[bytes[i] & 0x0F];
        }
        return new string(chars);
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.Interchange
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum UsdSupportLevel
    {
        Supported = 0,
        Partial = 1,
        Unsupported = 2
    }

    public sealed class UsdFeatureAssessment
    {
        public string FeatureId { get; init; } = string.Empty;
        public string FeatureName { get; init; } = string.Empty;
        public UsdSupportLevel SupportLevel { get; init; }
        public bool PresentInScene { get; init; }
        public int ObservedCount { get; init; }
        public string LossCode { get; init; } = string.Empty;
        public string Rationale { get; init; } = string.Empty;
    }

    public sealed class UsdCapabilityAssessment
    {
        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        public int SchemaVersion { get; init; } = 1;
        public string TargetFormat { get; init; } = "USDZ";
        public bool CanExportWithoutDataLoss { get; init; }
        public bool RecommendedForProduction { get; init; }
        public int SupportedFeatureCount { get; init; }
        public int PartialFeatureCount { get; init; }
        public int UnsupportedFeatureCount { get; init; }
        public int PresentPartialCount { get; init; }
        public int PresentUnsupportedCount { get; init; }
        public List<UsdFeatureAssessment> Features { get; init; } = new();
        public List<InterchangeLossEntry> ExpectedLosses { get; init; } = new();
        public string Summary { get; init; } = string.Empty;

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
    }

    /// <summary>
    /// Evaluates Unity and AssetStudio scene features against the capabilities of the built-in
    /// zero-dependency USDA and USDZ exporters, explicitly reporting supported, partial, and
    /// unsupported features without overstating fidelity.
    /// </summary>
    public static class UsdCapabilityEvaluator
    {
        public static UsdCapabilityAssessment EvaluateBaselineMatrix(string targetFormat = "USDZ")
        {
            return BuildAssessment(
                targetFormat: NormalizeTargetFormat(targetFormat),
                meshCount: 0,
                multiSubmeshCount: 0,
                uvMeshCount: 0,
                normalMeshCount: 0,
                tangentMeshCount: 0,
                vertexColorMeshCount: 0,
                frameCount: 0,
                materialCount: 0,
                textureCount: 0,
                skinCount: 0,
                blendShapeCount: 0,
                animationCount: 0,
                cameraCount: 0,
                lightCount: 0,
                customShaderMaterialCount: 0,
                computeShaderOrRuntimeCount: 0,
                sceneProvided: false);
        }

        public static UsdCapabilityAssessment Evaluate(IImported imported, string targetFormat = "USDZ")
        {
            ArgumentNullException.ThrowIfNull(imported);

            int meshCount = imported.MeshList?.Count ?? 0;
            int multiSubmeshCount = 0;
            int uvMeshCount = 0;
            int normalMeshCount = 0;
            int tangentMeshCount = 0;
            int vertexColorMeshCount = 0;
            int skinCount = 0;

            if (imported.MeshList != null)
            {
                for (int i = 0; i < imported.MeshList.Count; i++)
                {
                    var mesh = imported.MeshList[i];
                    if (mesh == null)
                    {
                        continue;
                    }

                    if (mesh.hasNormal)
                    {
                        normalMeshCount++;
                    }
                    if (mesh.hasTangent)
                    {
                        tangentMeshCount++;
                    }
                    if (mesh.hasColor)
                    {
                        vertexColorMeshCount++;
                    }
                    if (mesh.hasUV != null && mesh.hasUV.Any(static u => u))
                    {
                        uvMeshCount++;
                    }
                    if (mesh.BoneList != null && mesh.BoneList.Count > 0)
                    {
                        skinCount++;
                    }

                    var flatSubs = mesh.GetFlatSubmeshes();
                    int subCount = flatSubs?.Length ?? mesh.SubmeshList?.Count ?? 0;
                    if (subCount > 1)
                    {
                        multiSubmeshCount++;
                    }
                }
            }

            int frameCount = CountFrames(imported.RootFrame);
            int materialCount = imported.MaterialList?.Count ?? 0;
            int textureCount = imported.TextureList?.Count ?? 0;
            int blendShapeCount = imported.MorphList?.Count ?? 0;
            int animationCount = imported.AnimationList?.Count ?? 0;
            int cameraCount = imported.CameraList?.Count ?? 0;
            int lightCount = imported.LightList?.Count ?? 0;

            int customShaderMaterialCount = 0;
            if (imported.MaterialList != null)
            {
                for (int i = 0; i < imported.MaterialList.Count; i++)
                {
                    var mat = imported.MaterialList[i];
                    var meta = mat?.UnityShaderMetadata;
                    if (meta != null && (meta.FloatProperties.Count > 0 || meta.ColorProperties.Count > 0 || meta.Keywords.Count > 0))
                    {
                        customShaderMaterialCount++;
                    }
                }
            }

            return BuildAssessment(
                targetFormat: NormalizeTargetFormat(targetFormat),
                meshCount: meshCount,
                multiSubmeshCount: multiSubmeshCount,
                uvMeshCount: uvMeshCount,
                normalMeshCount: normalMeshCount,
                tangentMeshCount: tangentMeshCount,
                vertexColorMeshCount: vertexColorMeshCount,
                frameCount: frameCount,
                materialCount: materialCount,
                textureCount: textureCount,
                skinCount: skinCount,
                blendShapeCount: blendShapeCount,
                animationCount: animationCount,
                cameraCount: cameraCount,
                lightCount: lightCount,
                customShaderMaterialCount: customShaderMaterialCount,
                computeShaderOrRuntimeCount: 0,
                sceneProvided: true);
        }

        public static UsdCapabilityAssessment EvaluateAssetsManager(AssetsManager assetsManager, string targetFormat = "USDZ")
        {
            ArgumentNullException.ThrowIfNull(assetsManager);

            int meshCount = 0;
            int multiSubmeshCount = 0;
            int uvMeshCount = 0;
            int normalMeshCount = 0;
            int tangentMeshCount = 0;
            int vertexColorMeshCount = 0;
            int frameCount = 0;
            int materialCount = 0;
            int textureCount = 0;
            int skinCount = 0;
            int blendShapeCount = 0;
            int animationCount = 0;
            int cameraCount = 0;
            int lightCount = 0;
            int customShaderCount = 0;
            int computeOrRuntimeCount = 0;

            var handles = AssetStudio.BatchExport.ExportFilterEvaluator.GetAllHandles(assetsManager);
            for (int i = 0; i < handles.Count; i++)
            {
                var h = handles[i];
                switch (h.Type)
                {
                    case ClassIDType.Mesh:
                        meshCount++;
                        if (h.RealObject is Mesh mesh)
                        {
                            bool wasProcessed = mesh.IsDataProcessed;
                            mesh.EnsureProcessed();
                            try
                            {
                                if (mesh.m_SubMeshes != null && mesh.m_SubMeshes.Length > 1) multiSubmeshCount++;
                                if (mesh.m_UV0 != null && mesh.m_UV0.Length > 0) uvMeshCount++;
                                if (mesh.m_Normals != null && mesh.m_Normals.Length > 0) normalMeshCount++;
                                if (mesh.m_Tangents != null && mesh.m_Tangents.Length > 0) tangentMeshCount++;
                                if (mesh.m_Colors != null && mesh.m_Colors.Length > 0) vertexColorMeshCount++;
                                if (mesh.m_Skin != null && mesh.m_Skin.Length > 0) skinCount++;
                                if (mesh.m_Shapes?.channels != null && mesh.m_Shapes.channels.Length > 0) blendShapeCount++;
                            }
                            finally
                            {
                                if (!wasProcessed)
                                {
                                    mesh.ReleaseProcessedData();
                                }
                            }
                        }
                        break;
                    case ClassIDType.SkinnedMeshRenderer:
                        skinCount++;
                        break;
                    case ClassIDType.Transform:
                    case ClassIDType.RectTransform:
                        frameCount++;
                        break;
                    case ClassIDType.Material:
                        materialCount++;
                        break;
                    case ClassIDType.Texture2D:
                        textureCount++;
                        break;
                    case ClassIDType.AnimationClip:
                    case ClassIDType.AnimatorController:
                    case ClassIDType.AnimatorOverrideController:
                        animationCount++;
                        break;
                    case ClassIDType.Camera:
                        cameraCount++;
                        break;
                    case ClassIDType.Light:
                        lightCount++;
                        break;
                    case ClassIDType.Shader:
                        customShaderCount++;
                        break;
                    case ClassIDType.ComputeShader:
                    case ClassIDType.ParticleSystem:
                    case ClassIDType.MonoBehaviour:
                        computeOrRuntimeCount++;
                        break;
                }
            }

            return BuildAssessment(
                targetFormat: NormalizeTargetFormat(targetFormat),
                meshCount: meshCount,
                multiSubmeshCount: multiSubmeshCount,
                uvMeshCount: uvMeshCount,
                normalMeshCount: normalMeshCount,
                tangentMeshCount: tangentMeshCount,
                vertexColorMeshCount: vertexColorMeshCount,
                frameCount: frameCount,
                materialCount: materialCount,
                textureCount: textureCount,
                skinCount: skinCount,
                blendShapeCount: blendShapeCount,
                animationCount: animationCount,
                cameraCount: cameraCount,
                lightCount: lightCount,
                customShaderMaterialCount: customShaderCount,
                computeShaderOrRuntimeCount: computeOrRuntimeCount,
                sceneProvided: handles.Count > 0);
        }

        private static UsdCapabilityAssessment BuildAssessment(
            string targetFormat,
            int meshCount,
            int multiSubmeshCount,
            int uvMeshCount,
            int normalMeshCount,
            int tangentMeshCount,
            int vertexColorMeshCount,
            int frameCount,
            int materialCount,
            int textureCount,
            int skinCount,
            int blendShapeCount,
            int animationCount,
            int cameraCount,
            int lightCount,
            int customShaderMaterialCount,
            int computeShaderOrRuntimeCount,
            bool sceneProvided)
        {
            var features = new List<UsdFeatureAssessment>
            {
                new()
                {
                    FeatureId = "MeshGeometry",
                    FeatureName = "Triangle Mesh Geometry & Normals",
                    SupportLevel = UsdSupportLevel.Supported,
                    PresentInScene = meshCount > 0 || normalMeshCount > 0,
                    ObservedCount = meshCount,
                    Rationale = "Exported as UsdGeomMesh with points, faceVertexCounts, faceVertexIndices, extent, and vertex normals."
                },
                new()
                {
                    FeatureId = "UvChannels",
                    FeatureName = "UV Sets (UV0..UVn)",
                    SupportLevel = UsdSupportLevel.Supported,
                    PresentInScene = uvMeshCount > 0,
                    ObservedCount = uvMeshCount,
                    Rationale = "Exported as vertex-interpolated primvars:st (UV0) and primvars:st1..primvars:st7."
                },
                new()
                {
                    FeatureId = "VertexColors",
                    FeatureName = "Per-Vertex Colors & Opacity",
                    SupportLevel = UsdSupportLevel.Supported,
                    PresentInScene = vertexColorMeshCount > 0,
                    ObservedCount = vertexColorMeshCount,
                    Rationale = "Exported as primvars:displayColor (color3f[]) and primvars:displayOpacity (float[])."
                },
                new()
                {
                    FeatureId = "TransformHierarchy",
                    FeatureName = "Scene Graph Xform Hierarchy",
                    SupportLevel = UsdSupportLevel.Supported,
                    PresentInScene = frameCount > 0,
                    ObservedCount = frameCount,
                    Rationale = "Exported as nested UsdGeomXform prims with translate, rotateXYZ, and scale xformOps."
                },
                new()
                {
                    FeatureId = "PreviewSurfacePbr",
                    FeatureName = "UsdPreviewSurface PBR Materials",
                    SupportLevel = UsdSupportLevel.Supported,
                    PresentInScene = materialCount > 0,
                    ObservedCount = materialCount,
                    Rationale = "Standard diffuse/albedo, metallic, roughness, emissive, opacity, IOR, and UsdUVTexture slots map to UsdPreviewSurface."
                },
                new()
                {
                    FeatureId = "EmbeddedTexturesUsdz",
                    FeatureName = "Embedded Textures (USDZ 64-byte Aligned STORE)",
                    SupportLevel = UsdSupportLevel.Supported,
                    PresentInScene = textureCount > 0,
                    ObservedCount = textureCount,
                    Rationale = targetFormat == "USDZ"
                        ? "Textures are packaged uncompressed (STORE) on 64-byte boundaries inside the USDZ archive and referenced via UsdUVTexture."
                        : "Textures are written alongside the .usda layer and referenced via relative asset paths."
                },
                new()
                {
                    FeatureId = "MultiMaterialSubmeshes",
                    FeatureName = "Multi-Material Submeshes (GeomSubset)",
                    SupportLevel = UsdSupportLevel.Partial,
                    PresentInScene = multiSubmeshCount > 0,
                    ObservedCount = multiSubmeshCount,
                    LossCode = "UsdMultiMaterialSinglePreviewSurface",
                    Rationale = "Per-submesh material bindings are emitted via GeomSubset, but multi-pass shader semantics collapse to a single UsdPreviewSurface."
                },
                new()
                {
                    FeatureId = "VertexTangents",
                    FeatureName = "4-Component Vertex Tangents",
                    SupportLevel = UsdSupportLevel.Partial,
                    PresentInScene = tangentMeshCount > 0,
                    ObservedCount = tangentMeshCount,
                    LossCode = "UsdTangentsDerivedFromNormalsAndUv",
                    Rationale = "UsdPreviewSurface derives tangent frames from normals and primvars:st; explicit Unity 4-component tangent arrays are omitted."
                },
                new()
                {
                    FeatureId = "SkeletalSkinning",
                    FeatureName = "Skeletal Skinning (UsdSkel / SkelRoot / Weights)",
                    SupportLevel = UsdSupportLevel.Unsupported,
                    PresentInScene = skinCount > 0,
                    ObservedCount = skinCount,
                    LossCode = "UsdSkelNotSupported",
                    Rationale = "UsdSkel (SkelRoot, Skeleton, joint weights/indices, bind transforms) is not emitted; skinned meshes export in rest pose only."
                },
                new()
                {
                    FeatureId = "BlendShapes",
                    FeatureName = "Blend Shapes / Morph Targets (UsdSkelBlendShape)",
                    SupportLevel = UsdSupportLevel.Unsupported,
                    PresentInScene = blendShapeCount > 0,
                    ObservedCount = blendShapeCount,
                    LossCode = "UsdBlendShapesNotSupported",
                    Rationale = "UsdSkelBlendShape targets and weights are not serialized in the lightweight USDA/USDZ writer."
                },
                new()
                {
                    FeatureId = "Animations",
                    FeatureName = "Keyframed Animations (TimeSamples)",
                    SupportLevel = UsdSupportLevel.Unsupported,
                    PresentInScene = animationCount > 0,
                    ObservedCount = animationCount,
                    LossCode = "UsdTimeSamplesNotSupported",
                    Rationale = "Time-sampled TRS, skeletal, and blend-shape animation clips are not serialized; use GLB/glTF or FBX for animated rigs."
                },
                new()
                {
                    FeatureId = "Cameras",
                    FeatureName = "Scene Cameras (UsdGeomCamera)",
                    SupportLevel = UsdSupportLevel.Unsupported,
                    PresentInScene = cameraCount > 0,
                    ObservedCount = cameraCount,
                    LossCode = "UsdCamerasNotSupported",
                    Rationale = "Unity Camera components are not serialized as UsdGeomCamera prims."
                },
                new()
                {
                    FeatureId = "Lights",
                    FeatureName = "Scene Lights (UsdLux)",
                    SupportLevel = UsdSupportLevel.Unsupported,
                    PresentInScene = lightCount > 0,
                    ObservedCount = lightCount,
                    LossCode = "UsdLightsNotSupported",
                    Rationale = "Unity Light components are not serialized as UsdLux prims."
                },
                new()
                {
                    FeatureId = "CustomShadersAndShaderGraph",
                    FeatureName = "Custom Shaders / ShaderGraph / SRP Material Keywords",
                    SupportLevel = UsdSupportLevel.Unsupported,
                    PresentInScene = customShaderMaterialCount > 0,
                    ObservedCount = customShaderMaterialCount,
                    LossCode = "UsdCustomShaderNotSupported",
                    Rationale = "Custom Unity HLSL/ShaderGraph graphs, keywords, and non-PBR properties cannot be represented in UsdPreviewSurface."
                },
                new()
                {
                    FeatureId = "ComputeShadersAndSrpVolumes",
                    FeatureName = "ComputeShaders, SRP Volumes, Particles, and Runtime Scripts",
                    SupportLevel = UsdSupportLevel.Unsupported,
                    PresentInScene = computeShaderOrRuntimeCount > 0,
                    ObservedCount = computeShaderOrRuntimeCount,
                    LossCode = "UsdRuntimeFeaturesNotSupported",
                    Rationale = "Compute shaders, SRP post-processing volumes, particle systems, and MonoBehaviour runtime logic have no USD/USDZ representation."
                }
            };

            var expectedLosses = new List<InterchangeLossEntry>();
            int supportedCount = 0;
            int partialCount = 0;
            int unsupportedCount = 0;
            int presentPartial = 0;
            int presentUnsupported = 0;

            for (int i = 0; i < features.Count; i++)
            {
                var f = features[i];
                switch (f.SupportLevel)
                {
                    case UsdSupportLevel.Supported:
                        supportedCount++;
                        break;
                    case UsdSupportLevel.Partial:
                        partialCount++;
                        if (f.PresentInScene)
                        {
                            presentPartial++;
                            expectedLosses.Add(new InterchangeLossEntry
                            {
                                Category = MapCategory(f.FeatureId),
                                Severity = InterchangeLossSeverity.Warning,
                                Subject = f.FeatureId,
                                Message = $"{f.FeatureName} ({f.ObservedCount} observed): {f.Rationale}",
                                FormatLimit = f.LossCode
                            });
                        }
                        break;
                    case UsdSupportLevel.Unsupported:
                        unsupportedCount++;
                        if (f.PresentInScene)
                        {
                            presentUnsupported++;
                            expectedLosses.Add(new InterchangeLossEntry
                            {
                                Category = MapCategory(f.FeatureId),
                                Severity = InterchangeLossSeverity.Loss,
                                Subject = f.FeatureId,
                                Message = $"{f.FeatureName} ({f.ObservedCount} observed): {f.Rationale}",
                                FormatLimit = f.LossCode
                            });
                        }
                        break;
                }
            }

            bool lossless = sceneProvided && presentUnsupported == 0 && presentPartial == 0;
            bool recommended = sceneProvided && presentUnsupported == 0;

            string summary = !sceneProvided
                ? $"{targetFormat} capability matrix: {supportedCount} supported, {partialCount} partial, {unsupportedCount} unsupported features (static meshes, hierarchy, UV/colors, UsdPreviewSurface PBR supported; UsdSkel/animations/blendshapes/custom shaders unsupported)."
                : presentUnsupported > 0
                    ? string.Create(CultureInfo.InvariantCulture,
                        $"{targetFormat} export will incur data loss: {presentUnsupported} unsupported and {presentPartial} partial scene feature(s) detected. Prefer GLB or FBX for rigged/animated/custom-shader assets.")
                    : presentPartial > 0
                        ? string.Create(CultureInfo.InvariantCulture,
                            $"{targetFormat} export supported with {presentPartial} minor partial approximation(s) and zero unsupported scene features.")
                        : $"{targetFormat} export fully supports all detected scene features without loss.";

            return new UsdCapabilityAssessment
            {
                SchemaVersion = 1,
                TargetFormat = targetFormat,
                CanExportWithoutDataLoss = lossless,
                RecommendedForProduction = recommended,
                SupportedFeatureCount = supportedCount,
                PartialFeatureCount = partialCount,
                UnsupportedFeatureCount = unsupportedCount,
                PresentPartialCount = presentPartial,
                PresentUnsupportedCount = presentUnsupported,
                Features = features,
                ExpectedLosses = expectedLosses,
                Summary = summary
            };
        }

        private static InterchangeLossCategory MapCategory(string featureId) => featureId switch
        {
            "SkeletalSkinning" => InterchangeLossCategory.Skinning,
            "BlendShapes" => InterchangeLossCategory.BlendShape,
            "Animations" => InterchangeLossCategory.Animation,
            "Cameras" or "Lights" => InterchangeLossCategory.CameraOrLight,
            "CustomShadersAndShaderGraph" => InterchangeLossCategory.ShaderProperty,
            "MultiMaterialSubmeshes" => InterchangeLossCategory.Material,
            "VertexTangents" => InterchangeLossCategory.VertexAttribute,
            _ => InterchangeLossCategory.FormatLimit
        };

        private static string NormalizeTargetFormat(string? targetFormat)
        {
            if (string.Equals(targetFormat?.Trim(), "USDA", StringComparison.OrdinalIgnoreCase))
            {
                return "USDA";
            }
            return "USDZ";
        }

        private static int CountFrames(ImportedFrame? frame)
        {
            if (frame == null)
            {
                return 0;
            }

            int total = 0;
            var stack = new Stack<ImportedFrame>();
            stack.Push(frame);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                total++;
                for (int i = 0; i < current.Count; i++)
                {
                    stack.Push(current[i]);
                }
            }
            return total;
        }
    }
}
